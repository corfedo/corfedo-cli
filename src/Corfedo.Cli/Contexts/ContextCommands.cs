using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Corfedo.Client.Models;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Contexts;

/// <summary>
/// <c>corfedo contexts list|show|create|change|delete</c>: saved contexts, named repository lists of the member or of the workspace.
/// A context is named by ID or by name; a name means the member's own context before a workspace context of the same name, and
/// <c>--workspace</c> selects the workspace's. Changes and deletes send the revision just read and fail on a conflict without retrying.
/// </summary>
internal static class ContextCommands
{
    internal static void Register(RootCommand root, CliOutput output, ProfileStore profiles, Option<string?> selectedProfile, Option<int> timeout,
        ContextOpener open)
    {
        var group = new Command("contexts", "List, show, create, change and delete saved contexts.");
        root.Subcommands.Add(group);

        var list = new Command("list", "List your contexts, then the workspace's.");
        list.SetAction(async (parsed, ct) =>
        {
            await using var session = await OpenAsync(parsed, ct).ConfigureAwait(false);
            var contexts = await session.Client.ListAsync(ct).ConfigureAwait(false);
            return await output.WriteAsync("contexts list", json => JsonSerializer.Serialize(json, contexts, ContextJson.Default.SavedContextList), ct,
                text: writer =>
                {
                    if (contexts.Contexts.Count == 0) writer.WriteLine("No contexts.");
                    foreach (var context in contexts.Contexts) writer.WriteLine(Summary(context));
                }).ConfigureAwait(false);
        });
        group.Subcommands.Add(list);

        var show = new Command("show", "Show a context and its repositories.");
        var showContext = Context(); var showWorkspace = Workspace();
        show.Arguments.Add(showContext); show.Options.Add(showWorkspace);
        show.SetAction(async (parsed, ct) =>
        {
            await using var session = await OpenAsync(parsed, ct).ConfigureAwait(false);
            var id = await ResolveAsync(session.Client, parsed.GetRequiredValue(showContext), parsed.GetValue(showWorkspace), ct).ConfigureAwait(false);
            var detail = await session.Client.GetAsync(id, ct).ConfigureAwait(false);
            return await output.WriteAsync("contexts show", json => JsonSerializer.Serialize(json, detail, ContextJson.Default.SavedContextDetail), ct,
                text: writer => Detail(writer, detail)).ConfigureAwait(false);
        });
        group.Subcommands.Add(show);

        var create = new Command("create", "Create a context from repositories.");
        var createName = new Argument<string>("name") { Description = "Context name." };
        var createWorkspace = new Option<bool>("--workspace") { Description = "Create a workspace context that every member can use." };
        var createDescription = new Option<string?>("--description") { Description = "What the context is for." };
        var repositories = Repositories("--repo", "Repository name, repeatable.");
        var repositoryIds = RepositoryIds("--repo-id", "Repository ID, repeatable.");
        create.Arguments.Add(createName);
        foreach (var option in new Option[] { createWorkspace, createDescription, repositories, repositoryIds }) create.Options.Add(option);
        create.SetAction(async (parsed, ct) =>
        {
            var request = new CreateSavedContext
            {
                Name = parsed.GetRequiredValue(createName), Description = parsed.GetValue(createDescription),
                Owner = parsed.GetValue(createWorkspace) ? ContextOwner.Workspace : ContextOwner.Personal,
                Repositories = Selectors(parsed.GetValue(repositories), parsed.GetValue(repositoryIds))
            };
            await using var session = await OpenAsync(parsed, ct).ConfigureAwait(false);
            var context = await session.Client.CreateAsync(request, ct).ConfigureAwait(false);
            return await output.WriteAsync("contexts create", json => JsonSerializer.Serialize(json, context, ContextJson.Default.SavedContext), ct,
                text: writer => writer.WriteLine("Created " + Summary(context))).ConfigureAwait(false);
        });
        group.Subcommands.Add(create);

        var change = new Command("change", "Rename a context, change its description or its repositories.");
        var changeContext = Context(); var changeWorkspace = Workspace();
        var rename = new Option<string?>("--name") { Description = "New name." };
        var changeDescription = new Option<string?>("--description") { Description = "New description. An empty value removes it." };
        var add = Repositories("--add", "Repository name to add, repeatable.");
        var addIds = RepositoryIds("--add-id", "Repository ID to add, repeatable.");
        var remove = Repositories("--remove", "Repository name to remove, repeatable.");
        var removeIds = RepositoryIds("--remove-id", "Repository ID to remove, repeatable.");
        var removeInaccessible = new Option<bool>("--remove-inaccessible") { Description = "Remove the repositories you can no longer read." };
        change.Arguments.Add(changeContext);
        foreach (var option in new Option[] { changeWorkspace, rename, changeDescription, add, addIds, remove, removeIds, removeInaccessible })
            change.Options.Add(option);
        change.SetAction(async (parsed, ct) =>
        {
            var adding = Selectors(parsed.GetValue(add), parsed.GetValue(addIds));
            var removing = Selectors(parsed.GetValue(remove), parsed.GetValue(removeIds));
            var name = parsed.GetValue(rename); var description = parsed.GetValue(changeDescription);
            if (name is null && description is null && adding is null && removing is null && !parsed.GetValue(removeInaccessible))
                throw new CliException("nothing_to_change", 2);
            await using var session = await OpenAsync(parsed, ct).ConfigureAwait(false);
            var id = await ResolveAsync(session.Client, parsed.GetRequiredValue(changeContext), parsed.GetValue(changeWorkspace), ct).ConfigureAwait(false);
            var current = await session.Client.GetAsync(id, ct).ConfigureAwait(false);
            var context = await session.Client.ChangeAsync(id, new()
            {
                Revision = current.Context.Revision, Name = name, Description = description, Add = adding, Remove = removing,
                RemoveInaccessible = parsed.GetValue(removeInaccessible) ? true : null
            }, ct).ConfigureAwait(false);
            return await output.WriteAsync("contexts change", json => JsonSerializer.Serialize(json, context, ContextJson.Default.SavedContext), ct,
                text: writer => writer.WriteLine("Changed " + Summary(context))).ConfigureAwait(false);
        });
        group.Subcommands.Add(change);

        var delete = new Command("delete", "Delete a context.");
        var deleteContext = Context(); var deleteWorkspace = Workspace();
        var yes = new Option<bool>("--yes") { Required = true, Description = "Confirm the deletion." };
        delete.Arguments.Add(deleteContext); delete.Options.Add(deleteWorkspace); delete.Options.Add(yes);
        delete.SetAction(async (parsed, ct) =>
        {
            if (!parsed.GetValue(yes)) throw new CliException("confirmation_required", 2);
            await using var session = await OpenAsync(parsed, ct).ConfigureAwait(false);
            var id = await ResolveAsync(session.Client, parsed.GetRequiredValue(deleteContext), parsed.GetValue(deleteWorkspace), ct).ConfigureAwait(false);
            var current = await session.Client.GetAsync(id, ct).ConfigureAwait(false);
            await session.Client.DeleteAsync(id, current.Context.Revision, ct).ConfigureAwait(false);
            return await output.WriteAsync("contexts delete", json =>
            { json.WriteStartObject(); json.WriteString("contextId", id); json.WriteBoolean("deleted", true); json.WriteEndObject(); },
                ct, text: writer => writer.WriteLine($"Deleted context {TextPresentation.Safe(current.Context.Name)}.")).ConfigureAwait(false);
        });
        group.Subcommands.Add(delete);

        async Task<ContextSession> OpenAsync(ParseResult parsed, CancellationToken ct)
        {
            var profile = await profiles.ResolveAsync(parsed.GetValue(selectedProfile), ct).ConfigureAwait(false);
            return await open(profile, new() { RequestTimeout = TimeSpan.FromSeconds(parsed.GetValue(timeout)) }, ct).ConfigureAwait(false);
        }
    }

    private static Argument<string> Context() => new("context") { Description = "Context name or ID." };
    private static Option<bool> Workspace() => new("--workspace") { Description = "Use the workspace context when you have one with the same name." };
    private static Option<string[]> Repositories(string name, string description) => new(name) { Description = description };
    private static Option<long[]> RepositoryIds(string name, string description) => new(name) { Description = description };

    // A context is a static list, so names are exact; a glob would select repositories only once.
    internal static RepositorySelector[]? Selectors(string[]? names, long[]? ids)
    {
        if ((names ?? []).Any(name => name.IndexOfAny(['*', '?']) >= 0)) throw new CliException("context_repository_pattern", 2);
        if ((ids ?? []).Any(id => id <= 0)) throw new CliException("invalid_request", 2);
        RepositorySelector[] selectors = [.. (ids ?? []).Select(id => new RepositoryIdSelector { RepositoryId = id }),
            .. (names ?? []).Select(name => new RepositoryNameSelector { Name = name })];
        return selectors.Length == 0 ? null : selectors;
    }

    // An ID names a context directly. A name matches case-insensitively, the member's own context first unless --workspace is given.
    internal static async Task<Guid> ResolveAsync(IContextClient client, string value, bool workspace, CancellationToken ct)
    {
        if (Guid.TryParse(value, out var id)) return id;
        var contexts = (await client.ListAsync(ct).ConfigureAwait(false)).Contexts
            .Where(context => string.Equals(context.Name, value, StringComparison.OrdinalIgnoreCase)).ToArray();
        var match = workspace ? contexts.FirstOrDefault(context => context.Owner == ContextOwner.Workspace)
            : contexts.FirstOrDefault(context => context.Owner == ContextOwner.Personal) ?? contexts.FirstOrDefault();
        return match?.ContextId ?? throw new CliException("context_not_found", 5);
    }

    private static string Owner(Open<ContextOwner> owner) => owner.Known switch
    {
        ContextOwner.Workspace => "Workspace",
        ContextOwner.Personal => "Yours",
        _ => TextPresentation.Safe(owner.Label)
    };

    private static string Summary(SavedContext context)
    {
        var repositories = context.RepositoryCount == 1 ? "1 repository" : $"{context.RepositoryCount} repositories";
        if (context.InaccessibleCount is > 0 and var hidden) repositories += $", {hidden} you cannot read";
        return $"{TextPresentation.Safe(context.Name)}\t{Owner(context.Owner)}\t{repositories}\t{context.ContextId}";
    }

    private static void Detail(TextWriter writer, SavedContextDetail detail)
    {
        var context = detail.Context;
        writer.WriteLine(TextPresentation.Safe(context.Name));
        writer.WriteLine($"Owner: {Owner(context.Owner)}");
        if (context.Description is { } description) writer.WriteLine($"Description: {TextPresentation.Safe(description)}");
        writer.WriteLine($"ID: {context.ContextId}");
        writer.WriteLine($"Changed: {context.ChangedAt:u}");
        writer.WriteLine($"Repositories: {context.RepositoryCount}"
            + (context.InaccessibleCount is > 0 and var hidden ? $" ({hidden} you cannot read)" : ""));
        foreach (var repository in detail.Repositories)
            writer.WriteLine($"{TextPresentation.Safe(repository.Name)}\t{Status(repository.Status)}\t{repository.RepositoryId.ToString(CultureInfo.InvariantCulture)}");
    }

    private static string Status(Open<ContextRepositoryStatus> status) => status.Known switch
    {
        ContextRepositoryStatus.Searchable => "searchable",
        ContextRepositoryStatus.Indexing => "indexing",
        ContextRepositoryStatus.Unavailable => "unavailable",
        ContextRepositoryStatus.Failed => "indexing failed",
        null => TextPresentation.Safe(status.Label),
        _ => "not indexed"
    };
}
