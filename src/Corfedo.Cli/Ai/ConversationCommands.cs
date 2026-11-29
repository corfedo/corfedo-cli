using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Client.Models;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Ai;

/// <summary><c>corfedo conversations list|show|delete</c>: the conversations started through the API with this profile's identity.</summary>
internal static class ConversationCommands
{
    internal static void Register(RootCommand root, CliOutput output, ProfileStore profiles, Option<string?> selectedProfile, Option<int> timeout,
        AiOpener open)
    {
        var group = new Command("conversations", "List, show and delete conversations with Corfedo's agent.");
        root.Subcommands.Add(group);

        var list = new Command("list", "List conversations, most recently active first.");
        var listLimit = new Option<int>("--limit") { DefaultValueFactory = _ => 20, Description = "Conversations per page, 1 to 100." };
        var cursor = new Option<string?>("--cursor") { Description = "Continue from a previous page." };
        list.Options.Add(listLimit); list.Options.Add(cursor);
        list.SetAction(async (parsed, ct) =>
        {
            if (parsed.GetValue(listLimit) is < 1 or > 100 || parsed.GetValue(cursor) is { Length: 0 }) throw new CliException("invalid_request", 2);
            await using var session = await OpenAsync(parsed, ct).ConfigureAwait(false);
            var page = await session.Client.ListConversationsAsync(parsed.GetValue(listLimit), parsed.GetValue(cursor), ct).ConfigureAwait(false);
            return await output.WriteAsync("conversations list", json => JsonSerializer.Serialize(json, page, AiJson.Default.AiConversationPage), ct,
                pagination: json =>
                {
                    json.WriteStartObject(); json.WriteString("continuation", page.NextCursor);
                    json.WriteBoolean("exhausted", page.NextCursor is null); json.WriteBoolean("stoppedByClientLimit", false); json.WriteEndObject();
                }, text: writer =>
                {
                    if (page.Conversations.Count == 0) writer.WriteLine("No conversations.");
                    foreach (var item in page.Conversations)
                        writer.WriteLine($"{item.ConversationId}\t{item.LastActivityAt:u}\t{TextPresentation.Safe(item.Title)}{(item.Running ? " (running)" : "")}");
                    if (page.NextCursor is { } next) writer.WriteLine($"More: --cursor {TextPresentation.Safe(next)}");
                }).ConfigureAwait(false);
        });
        group.Subcommands.Add(list);

        var show = new Command("show", "Show a conversation's messages with their answers.");
        var showId = new Argument<Guid>("id") { Description = "Conversation ID." };
        var showLimit = new Option<int>("--limit") { DefaultValueFactory = _ => 20, Description = "Latest messages to show, 1 to 50." };
        var before = new Option<int?>("--before-ordinal") { Description = "Show the messages before this message number." };
        show.Arguments.Add(showId); show.Options.Add(showLimit); show.Options.Add(before);
        show.SetAction(async (parsed, ct) =>
        {
            if (parsed.GetValue(showLimit) is < 1 or > 50 || parsed.GetValue(before) < 2) throw new CliException("invalid_request", 2);
            await using var session = await OpenAsync(parsed, ct).ConfigureAwait(false);
            var conversation = await session.Client.GetConversationAsync(parsed.GetValue(showId), parsed.GetValue(showLimit), parsed.GetValue(before), ct)
                .ConfigureAwait(false);
            return await output.WriteAsync("conversations show", json => Conversation(conversation).WriteTo(json), ct,
                text: writer => Conversation(writer, conversation)).ConfigureAwait(false);
        });
        group.Subcommands.Add(show);

        var delete = new Command("delete", "Delete a conversation.");
        var deleteId = new Argument<Guid>("id") { Description = "Conversation ID." };
        var yes = new Option<bool>("--yes") { Required = true, Description = "Confirm the deletion." };
        delete.Arguments.Add(deleteId); delete.Options.Add(yes);
        delete.SetAction(async (parsed, ct) =>
        {
            if (!parsed.GetValue(yes)) throw new CliException("confirmation_required", 2);
            var id = parsed.GetValue(deleteId);
            var profile = await profiles.ResolveAsync(parsed.GetValue(selectedProfile), ct).ConfigureAwait(false);
            await using (var session = await open(profile, new() { RequestTimeout = TimeSpan.FromSeconds(parsed.GetValue(timeout)) }, ct).ConfigureAwait(false))
                await session.Client.DeleteConversationAsync(id, ct).ConfigureAwait(false);
            await profiles.MutateAsync((config, _) =>
            {
                var index = config.Profiles.FindIndex(x => x.Name == profile.Name && x.LastConversationId == id);
                if (index >= 0) config.Profiles[index] = config.Profiles[index] with { LastConversationId = null };
                return Task.CompletedTask;
            }, ct).ConfigureAwait(false);
            return await output.WriteAsync("conversations delete", json =>
            { json.WriteStartObject(); json.WriteString("conversationId", id); json.WriteBoolean("deleted", true); json.WriteEndObject(); },
                ct, text: writer => writer.WriteLine($"Deleted conversation {id}.")).ConfigureAwait(false);
        });
        group.Subcommands.Add(delete);

        async Task<AiSession> OpenAsync(ParseResult parsed, CancellationToken ct)
        {
            var profile = await profiles.ResolveAsync(parsed.GetValue(selectedProfile), ct).ConfigureAwait(false);
            return await open(profile, new() { RequestTimeout = TimeSpan.FromSeconds(parsed.GetValue(timeout)) }, ct).ConfigureAwait(false);
        }
    }

    // The conversation as the API returns it, each run with its answer rendered as text and its rendered citations.
    internal static JsonNode Conversation(AiConversation conversation)
    {
        var node = JsonSerializer.SerializeToNode(conversation, AiJson.Default.AiConversation)!;
        var messages = node["messages"]!.AsArray();
        for (var m = 0; m < conversation.Messages.Count; m++)
        {
            var runs = messages[m]!["runs"]!.AsArray();
            for (var r = 0; r < conversation.Messages[m].Runs.Count; r++)
            {
                var run = conversation.Messages[m].Runs[r];
                var rendered = AnswerRendering.Render(run.Answer, run.Citations);
                using var buffer = new MemoryStream();
                using (var json = new Utf8JsonWriter(buffer))
                {
                    json.WriteStartObject();
                    AnswerRendering.WriteCitations(json, rendered.Citations);
                    json.WriteEndObject();
                }
                runs[r]!["text"] = rendered.Text;
                runs[r]!["renderedCitations"] = JsonNode.Parse(buffer.ToArray())!["citations"]!.DeepClone();
            }
        }
        return node;
    }

    private static void Conversation(TextWriter writer, AiConversation conversation)
    {
        writer.WriteLine($"{TextPresentation.Safe(conversation.Title)}{(conversation.Running ? " (running)" : "")}");
        writer.WriteLine($"{conversation.ConversationId}\tlast active {conversation.LastActivityAt:u}");
        if (conversation.EarlierBeforeOrdinal is { } earlier) writer.WriteLine($"Earlier messages: --before-ordinal {earlier}");
        foreach (var message in conversation.Messages)
        {
            writer.WriteLine();
            writer.WriteLine($"Message {message.Ordinal}, {message.CreatedAt:u}");
            foreach (var line in TextPresentation.Safe(message.Text).Split('\n')) writer.WriteLine("> " + line);
            foreach (var run in message.Runs)
            {
                writer.WriteLine();
                writer.WriteLine(run.Outcome is { } outcome ? $"Run {run.RunId}: {TextPresentation.Safe(outcome.Label)}"
                    + (run.FailureCategory is { } category ? $" ({TextPresentation.Safe(category)})" : "") : $"Run {run.RunId}: {TextPresentation.Safe(run.Status.Label)}");
                if (AnswerRendering.Render(run.Answer, run.Citations).Text is { } answer) writer.WriteLine(TextPresentation.Safe(answer));
            }
        }
    }
}
