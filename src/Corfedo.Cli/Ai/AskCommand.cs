using System.CommandLine;
using System.CommandLine.Parsing;
using System.Runtime.InteropServices;
using System.Text.Json;
using Corfedo.Client;
using Corfedo.Client.Models;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Ai;

internal sealed record AskArguments(string Text, Guid? Conversation, bool Continue, string[] Repositories, bool NoStream,
    string Format, string? Profile, TimeSpan Timeout, bool AllowPartial);

/// <summary>
/// <c>corfedo ask</c>: sends one message to Corfedo's agent and prints the run's answer; the profile set for API access answers. It
/// declares no client tools. Text output streams the
/// provisional step text on a terminal and replaces it with the answer; elsewhere it prints only the answer. JSON lines carry each event as
/// received and end with the result. The first interrupt requests cancellation of the run and exits; a second exits at once.
/// </summary>
internal static class AskCommand
{
    private static readonly TimeSpan CancellationBound = TimeSpan.FromSeconds(5);

    internal static void Register(RootCommand root, CliOutput output, ProfileStore profiles, Option<string?> selectedProfile, Option<int> timeout,
        Option<bool> allowPartial, Option<string> format, TextWriter stderr, CliTerminal terminal, AiOpener open)
    {
        var command = new Command("ask", "Ask Corfedo's agent about your code and print its answer.");
        var text = new Argument<string>("text") { Description = "The question or request." };
        var conversation = new Option<Guid?>("--conversation") { Description = "Continue this conversation." };
        var continuing = new Option<bool>("--continue") { Description = "Continue the last conversation of this profile." };
        var repositories = new Option<string[]>("--repo") { Description = "Repository name or glob to restrict the answer to; repeatable." };
        var json = new Option<bool>("--json") { Description = "Print each event and the result as JSON lines, the same as --format jsonl." };
        var noStream = new Option<bool>("--no-stream") { Description = "Wait for the answer without showing progress." };
        command.Arguments.Add(text);
        foreach (var option in new Option[] { conversation, continuing, repositories, json, noStream }) command.Options.Add(option);
        command.SetAction((parsed, ct) =>
        {
            if (parsed.GetValue(json) && parsed.GetResult(format) is { Implicit: false } && parsed.GetValue(format) != "jsonl")
                throw new CliException("json_requires_jsonl", 2);
            return RunAsync(new(parsed.GetRequiredValue(text), parsed.GetValue(conversation), parsed.GetValue(continuing),
                parsed.GetValue(repositories) ?? [], parsed.GetValue(noStream),
                parsed.GetValue(json) ? "jsonl" : parsed.GetValue(format)!, parsed.GetValue(selectedProfile),
                TimeSpan.FromSeconds(parsed.GetValue(timeout)), parsed.GetValue(allowPartial)), output, profiles, stderr, terminal, open, ct);
        });
        root.Subcommands.Add(command);
    }

    internal static async Task<int> RunAsync(AskArguments args, CliOutput output, ProfileStore profiles, TextWriter stderr, CliTerminal terminal,
        AiOpener open, CancellationToken ct)
    {
        output.Text = args.Format == "text";
        var lines = args.Format == "jsonl";
        if (args.Conversation is not null && args.Continue) throw new CliException("conversation_and_continue", 2);
        if (string.IsNullOrWhiteSpace(args.Text)) throw new CliException("invalid_request", 2);
        var profile = await profiles.ResolveAsync(args.Profile, ct).ConfigureAwait(false);
        var message = new SendAiMessage
        {
            ConversationId = args.Conversation
                ?? (args.Continue ? profile.LastConversationId ?? throw new CliException("no_previous_conversation", 2) : null),
            ClientMessageId = Guid.NewGuid(), Text = args.Text,
            Sources = args.Repositories.Length == 0 ? null : new() { Mode = AiSourceMode.Only, Repositories = Selectors(args.Repositories) }
        };
        await using var session = await open(profile, new() { RequestTimeout = args.Timeout }, ct).ConfigureAwait(false);
        var client = session.Client;
        var progress = output.Text && !args.NoStream ? new TerminalProgress(output, stderr, terminal) : null;
        Guid? runId = null, remembered = null;
        var interrupts = 0;
        // The first interrupt cancels the command, which then cancels the run; a second one exits without waiting for that.
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, _ =>
        {
            if (Interlocked.Increment(ref interrupts) > 1) Environment.Exit(130);
        });
        try
        {
            AiRunResult result;
            if (args.NoStream) result = await WaitAsync().ConfigureAwait(false);
            else result = await client.StreamAsync(message, async (item, token) =>
            {
                if (item is AiRunStartedEvent started)
                {
                    runId = started.RunId;
                    await RememberAsync(started.ConversationId).ConfigureAwait(false);
                }
                if (progress is not null) await progress.ApplyAsync(item, token).ConfigureAwait(false);
                else if (lines)
                    await output.WriteAsync("ask", json => JsonSerializer.Serialize(json, item, AiJson.Default.AiRunEvent), token, recordType: "event")
                        .ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            await RememberAsync(result.ConversationId).ConfigureAwait(false);
            if (progress is not null) await progress.ClearAsync(ct).ConfigureAwait(false);
            return await PresentAsync(result, args, output, stderr, lines, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CancelRunAsync(client, runId, args.NoStream ? message : null).ConfigureAwait(false);
            await ClearAsync().ConfigureAwait(false);
            return await output.WriteAsync("ask", null, CancellationToken.None, "cancelled", 130, recordType: lines ? "result" : null).ConfigureAwait(false);
        }
        catch (CorfedoClientException error)
        {
            await ClearAsync().ConfigureAwait(false);
            var failure = ResultPolicy.Failure(error);
            return await output.WriteAsync("ask", null, CancellationToken.None, failure.Code, failure.Exit, sdkError: error,
                recordType: lines ? "result" : null).ConfigureAwait(false);
        }

        // Without streaming, the server ends a wait at the credential's admitted lifetime; the same message then returns its run again.
        async Task<AiRunResult> WaitAsync()
        {
            while (true)
            {
                var result = await client.SendAsync(message, ct).ConfigureAwait(false);
                runId = result.RunId;
                await RememberAsync(result.ConversationId).ConfigureAwait(false);
                if (result.Status.Known is not (AiRunStatus.Queued or AiRunStatus.Running or AiRunStatus.CancelRequested)) return result;
            }
        }

        async Task RememberAsync(Guid conversationId)
        {
            if (remembered == conversationId) return;
            remembered = conversationId;
            using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await profiles.MutateAsync((config, _) =>
            {
                var index = config.Profiles.FindIndex(x => x.Name == profile.Name);
                // A profile replaced since this command resolved it keeps its own last conversation.
                if (index >= 0 && config.Profiles[index] with { LastConversationId = null } == profile with { LastConversationId = null })
                    config.Profiles[index] = config.Profiles[index] with { LastConversationId = conversationId };
                return Task.CompletedTask;
            }, settlement.Token).ConfigureAwait(false);
        }

        async Task ClearAsync()
        {
            if (progress is null || output.SinkIncomplete) return;
            try { await progress.ClearAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (CliException) { }
        }
    }

    internal static RepositorySelector[] Selectors(IEnumerable<string> repositories) => [.. repositories.Select<string, RepositorySelector>(repository =>
        repository.IndexOfAny(['*', '?']) >= 0 ? new RepositoryGlobSelector { Pattern = repository } : new RepositoryNameSelector { Name = repository })];

    // Requests cancellation within a short bound. A message sent without streaming has no known run until it is answered, so it is sent
    // again as a stream: its client message ID returns the existing run, whose start names it.
    private static async Task CancelRunAsync(IAiClient client, Guid? runId, SendAiMessage? unanswered)
    {
        using var bound = new CancellationTokenSource(CancellationBound);
        try
        {
            if (runId is null && unanswered is not null)
            {
                using var started = CancellationTokenSource.CreateLinkedTokenSource(bound.Token);
                try
                {
                    await client.StreamAsync(unanswered, (item, _) =>
                    {
                        if (item is AiRunStartedEvent start) { runId = start.RunId; started.Cancel(); }
                        return Task.CompletedTask;
                    }, started.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (runId is not null) { }
            }
            if (runId is { } run) await client.CancelAsync(run, bound.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is CorfedoClientException or OperationCanceledException or CliException) { }
    }

    private static async Task<int> PresentAsync(AiRunResult result, AskArguments args, CliOutput output, TextWriter stderr, bool lines,
        CancellationToken ct)
    {
        if (result.Status != AiRunStatus.Ended) throw new CliException("contract_incompatible", 8);
        var policy = AiPresentation.Policy(result.Outcome ?? throw new CliException("contract_incompatible", 8));
        var rendered = AnswerRendering.Render(result.Answer, result.Citations);
        if (output.Text && AiPresentation.Note(result.Outcome.Value, result.FailureCategory) is { } note)
            await stderr.WriteLineAsync(note).ConfigureAwait(false);
        return await output.WriteAsync("ask", json => AiPresentation.WriteResult(json, result, rendered), ct, policy.Error,
            args.AllowPartial && policy.Exit == 7 ? 0 : policy.Exit, policy.Outcome, recordType: lines ? "result" : null,
            text: writer => { if (rendered.Text is { } answer) writer.WriteLine(TextPresentation.Safe(answer)); }).ConfigureAwait(false);
    }
}
