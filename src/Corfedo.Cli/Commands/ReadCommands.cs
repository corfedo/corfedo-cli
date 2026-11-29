using System.CommandLine;
using System.Globalization;
using System.CommandLine.Parsing;
using Corfedo.Client;
using Corfedo.Client.Models;
using Corfedo.Client.Pagination;
using Corfedo.Client.Serialization;
using Corfedo.Cli.Composition;
using Corfedo.Cli.Input;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Commands;

internal static class ReadCommands
{
    internal static void Register(RootCommand root, CliOutput output, ProfileStore profiles, Option<string?> selectedProfile,
        Option<int> timeout, Option<bool> allowPartial, Option<string> format, Stream stdin, CancellationToken userCancellation, CancellationToken deadlineCancellation)
    {
        var connection = Group(root, "connection");
        var show = new Command("show", "Inspect the authenticated connection.");
        show.SetAction(async (parsed, ct) =>
        {
            await using var held = await OpenAsync(parsed, selectedProfile, profiles, timeout, ct).ConfigureAwait(false);
            var result = await held.Client.Connection.GetAsync(ct).ConfigureAwait(false);
            return await output.WriteAsync("connection show", json => json.WriteRawValue(CorfedoWire.Serialize(result)), ct, text: writer => TextPresentation.Read(writer, result)).ConfigureAwait(false);
        });
        connection.Subcommands.Add(show);
        var repositories = Group(root, "repositories");
        var list = new Command("list", "List authorized repositories.");
        var limit = new Option<int>("--limit") { DefaultValueFactory = _ => 25 };
        var cursor = new Option<string?>("--cursor") { Description = "Continue from the cursor a previous page returned." };
        var allRepositories = new Option<bool>("--all");
        var repositoryPages = new Option<int>("--max-pages") { DefaultValueFactory = _ => 20 };
        list.Options.Add(limit); list.Options.Add(cursor);
        list.Options.Add(allRepositories); list.Options.Add(repositoryPages);
        list.SetAction(async (parsed, ct) =>
        {
            if (parsed.GetValue(limit) is < 1 or > 100 || parsed.GetValue(cursor) is "") throw new CliException("invalid_request", 2);
            ValidatePagination(parsed.GetValue(allRepositories), parsed.GetValue(repositoryPages), parsed.GetValue(format)!);
            await using var held = await OpenAsync(parsed, selectedProfile, profiles, timeout, ct).ConfigureAwait(false);
            if (parsed.GetValue(allRepositories))
                return await PageOutput.WriteAsync("repositories list", held.Client.Pages.RepositoriesAsync(parsed.GetValue(limit), parsed.GetValue(cursor),
                    new() { MaximumPages = parsed.GetValue(repositoryPages), Timeout = TimeSpan.FromSeconds(parsed.GetValue(timeout)) }),
                    CorfedoWire.Serialize, page => new("complete", 0, page.NextCursor, true),
                    parsed.GetValue(cursor), output, parsed.GetValue(allowPartial), ct, userCancellation, deadlineCancellation).ConfigureAwait(false);
            var page = await held.Client.Repositories.ListAsync(parsed.GetValue(limit), parsed.GetValue(cursor), ct).ConfigureAwait(false);
            var policy = new ResultPolicy("complete", 0, page.NextCursor, true);
            return await PresentAsync("repositories list", page, CorfedoWire.Serialize, policy, output, false, ct).ConfigureAwait(false);
        });
        repositories.Subcommands.Add(list);
        var scope = Group(root, "scope");
        Add(scope, "lookup", "scope lookup", "Look up repository, saved-context and owner names by prefix.", CorfedoWire.ParseLookupScopeNames,
            (client, request, ct) => client.Scope.LookupAsync(request, ct), CorfedoWire.Serialize, _ => new("complete", 0));

        var searchQuery = new Option<string?>("--query") { Description = "Words are ranked; \"…\" and /…/ match exactly; uppercase AND, OR and NOT combine them; filters such as repo:, file: and lang: narrow the search." };
        Add(root, "search", "search", "Search code.", CorfedoWire.ParseSearchCode,
            (client, request, ct) => client.Search.SearchAsync(request, ct), CorfedoWire.Serialize, ResultPolicy.Search, [searchQuery],
            parsed => parsed.GetValue(searchQuery) is { } query ? Valid(new SearchCode { Query = query }, CorfedoWire.Serialize) : null,
            (client, request, bounds) => client.Pages.SearchAsync(request, bounds), request => request.Continuation);

        var readRepo = Repo(); var readPath = FilePath(); var readRevision = Revision();
        var lines = new Option<string?>("--lines") { Description = "1-based inclusive line range START:END; START: reads to the file end." };
        var maximumBytes = new Option<int?>("--max-bytes") { Description = "Maximum bytes to return." };
        Add(root, "read", "read", "Read a file by repository and path.", CorfedoWire.ParseReadCodeFile,
            (client, request, ct) => client.Code.ReadFileAsync(request, ct), CorfedoWire.Serialize, ResultPolicy.File,
            [readRepo, readPath, readRevision, lines, maximumBytes],
            parsed => parsed.GetValue(readRepo) is { } repository && parsed.GetValue(readPath) is { } path
                ? ReadFile(repository, path, parsed.GetValue(readRevision), parsed.GetValue(lines), parsed.GetValue(maximumBytes)) : null);

        var treeRepo = Repo(); var treeRevision = Revision();
        var directory = new Argument<string?>("dir") { Arity = ArgumentArity.ZeroOrOne, Description = "Repository-relative directory without a trailing slash; default the root." };
        Add(root, "tree", "tree", "List the entries in a repository directory.", CorfedoWire.ParseListCodeTree,
            (client, request, ct) => client.Code.ListTreeAsync(request, ct), CorfedoWire.Serialize, ResultPolicy.Tree, [treeRepo, directory, treeRevision],
            parsed => parsed.GetValue(treeRepo) is { } repository ? Tree(repository, parsed.GetValue(directory), parsed.GetValue(treeRevision)) : null,
            (client, request, bounds) => client.Pages.TreeAsync(request, bounds), request => request.Continuation);

        var outlineRepo = Repo(); var outlinePath = FilePath(); var outlineRevision = Revision();
        Add(root, "outline", "outline", "List the declarations in a file.", CorfedoWire.ParseListCodeSymbols,
            (client, request, ct) => client.Code.ListSymbolsAsync(request, ct), CorfedoWire.Serialize, ResultPolicy.FileSymbols, [outlineRepo, outlinePath, outlineRevision],
            parsed => parsed.GetValue(outlineRepo) is { } repository && parsed.GetValue(outlinePath) is { } path
                ? Outline(repository, path, parsed.GetValue(outlineRevision)) : null,
            (client, request, bounds) => client.Pages.FileSymbolsAsync(request, bounds), request => request.Continuation);

        var symbolName = new Argument<string?>("name") { Arity = ArgumentArity.ZeroOrOne, Description = "Symbol name, substring or regex, per --match." };
        var match = new Option<SymbolNameMatch?>("--match") { Description = "exact (default), contains or regex." };
        var kind = new Option<CodeDeclarationKind?>("--kind") { Description = "Declaration kind to return." };
        var scopeRepositories = new Option<string[]>("--repo") { Description = "Repository name or glob to restrict to; repeatable." };
        Add(root, "symbols", "symbols", "Find symbol declarations by name across repositories.", CorfedoWire.ParseLookupCodeSymbols,
            (client, request, ct) => client.Symbols.LookupAsync(request, ct), CorfedoWire.Serialize, ResultPolicy.Symbols, [symbolName, match, kind, scopeRepositories],
            parsed => parsed.GetValue(symbolName) is { } name
                ? Symbols(name, parsed.GetValue(match), parsed.GetValue(kind), parsed.GetValue(scopeRepositories)) : null);

        var chunksRepo = Repo(); var chunksPath = FilePath(); var chunksRevision = Revision();
        var spans = new Option<string[]>("--span") { Description = "Half-open UTF-8 byte range START:END; repeatable." };
        Add(root, "chunks", "chunks", "Read snippets around byte spans of a file.", CorfedoWire.ParseReadCodeChunks,
            (client, request, ct) => client.Code.ReadChunksAsync(request, ct), CorfedoWire.Serialize, ResultPolicy.Chunks, [chunksRepo, chunksPath, spans, chunksRevision],
            parsed => parsed.GetValue(chunksRepo) is { } repository && parsed.GetValue(chunksPath) is { } path
                ? Chunks(repository, path, parsed.GetValue(spans), parsed.GetValue(chunksRevision)) : null);

        Add(root, "completions", "completions", "Suggest filename, path or symbol prefixes.", CorfedoWire.ParseCompleteCode,
            (client, request, ct) => client.Completions.GetAsync(request, ct), CorfedoWire.Serialize, ResultPolicy.Completions);

        // Each command builds its request from its arguments or reads the whole request with --request.
        void Add<TRequest, TResult>(Command parent, string name, string fullName, string description,
            Func<ReadOnlyMemory<byte>, TRequest> parse, Func<CorfedoClient, TRequest, CancellationToken, Task<TResult>> invoke,
            Func<TResult, byte[]> serialize, Func<TResult, ResultPolicy> classify, Symbol[]? inputs = null, Func<ParseResult, TRequest?>? build = null,
            Func<CorfedoClient, TRequest, PageTraversalOptions, IAsyncEnumerable<TResult>>? paginate = null, Func<TRequest, string?>? initial = null)
            where TRequest : class
        {
            var command = new Command(name, description);
            var request = new Option<string?>("--request") { Description = "UTF-8 request file with the complete API request, or '-' for standard input." };
            var all = new Option<bool>("--all");
            var maximumPages = new Option<int>("--max-pages") { DefaultValueFactory = _ => 20 };
            foreach (var input in inputs ?? [])
                if (input is Argument argument) command.Arguments.Add(argument); else command.Options.Add((Option)input);
            command.Options.Add(request);
            if (paginate is not null) { command.Options.Add(all); command.Options.Add(maximumPages); }
            command.SetAction(async (parsed, ct) =>
            {
                var file = parsed.GetValue(request);
                var given = (inputs ?? []).Any(input => parsed.GetResult(input) is { } result
                    && (result is ArgumentResult argument ? argument.Tokens.Count > 0 : result is OptionResult { Implicit: false }));
                // A request file carries the whole request; arguments apply only without it.
                if (file is not null && given) throw new CliException("request_excludes_arguments", 2);
                var traversing = paginate is not null && parsed.GetValue(all);
                if (paginate is not null) ValidatePagination(traversing, parsed.GetValue(maximumPages), parsed.GetValue(format)!);
                var model = file is not null ? parse(await RequestInput.ReadAsync(file, stdin, ct).ConfigureAwait(false))
                    : build?.Invoke(parsed) ?? throw new CliException("request_or_arguments_required", 2);
                await using var held = await OpenAsync(parsed, selectedProfile, profiles, timeout, ct).ConfigureAwait(false);
                if (traversing)
                    return await PageOutput.WriteAsync(fullName, paginate!(held.Client, model,
                        new() { MaximumPages = parsed.GetValue(maximumPages), Timeout = TimeSpan.FromSeconds(parsed.GetValue(timeout)) }),
                        serialize, classify, initial!(model), output, parsed.GetValue(allowPartial), ct, userCancellation, deadlineCancellation).ConfigureAwait(false);
                var result = await invoke(held.Client, model, ct).ConfigureAwait(false);
                return await PresentAsync(fullName, result, serialize, classify(result), output, parsed.GetValue(allowPartial), ct).ConfigureAwait(false);
            });
            parent.Subcommands.Add(command);
        }
    }

    private static Argument<string?> Repo() => new("repo")
    { Arity = ArgumentArity.ZeroOrOne, Description = "Repository name: canonical (github.com/owner/name) or a unique current name (owner/name)." };
    private static Argument<string?> FilePath() => new("path") { Arity = ArgumentArity.ZeroOrOne, Description = "Repository-relative path with / separators." };
    private static Option<string?> Revision() => new("--rev")
    { Description = "Commit SHA or a unique prefix of at least 7 hexadecimal characters; default the serving commit." };

    // Serialization applies the SDK's request validation before any profile or network use.
    private static T Valid<T>(T request, Func<T, byte[]> serialize) { serialize(request); return request; }

    // API requests built from positional addresses and options.
    internal static ReadCodeFile ReadFile(string repository, string path, string? revision, string? lines, int? maximumBytes) => Valid(new ReadCodeFile
    { Repository = repository, Path = path, Revision = revision, MaximumBytes = maximumBytes, Lines = lines is null ? null : Lines(lines) }, CorfedoWire.Serialize);
    internal static ListCodeTree Tree(string repository, string? directory, string? revision) =>
        Valid(new ListCodeTree { Repository = repository, Directory = directory ?? "", Revision = revision }, CorfedoWire.Serialize);
    internal static ListCodeSymbols Outline(string repository, string path, string? revision) =>
        Valid(new ListCodeSymbols { Repository = repository, Path = path, Revision = revision }, CorfedoWire.Serialize);
    internal static LookupCodeSymbols Symbols(string name, SymbolNameMatch? match, CodeDeclarationKind? kind, string[]? repositories) => Valid(new LookupCodeSymbols
    {
        Name = name, Match = match ?? SymbolNameMatch.Exact, Kind = kind,
        Scope = repositories is { Length: > 0 } ? new()
        {
            Repositories = repositories.Select<string, RepositorySelector>(repository => repository.IndexOfAny(['*', '?']) >= 0
                ? new RepositoryGlobSelector { Pattern = repository } : new RepositoryNameSelector { Name = repository }).ToArray()
        } : null
    }, CorfedoWire.Serialize);
    internal static ReadCodeChunks Chunks(string repository, string path, string[]? spans, string? revision) => Valid(new ReadCodeChunks
    { Repository = repository, Path = path, Revision = revision, Spans = (spans ?? []).Select(Bytes).ToArray() }, CorfedoWire.Serialize);

    private static CodeLineSelection Lines(string value)
    {
        var parts = value.Split(':');
        uint end = 0;
        if (parts.Length != 2 || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            || parts[1].Length != 0 && !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out end))
            throw new CliException("invalid_lines", 2);
        return new() { Start = start, End = parts[1].Length == 0 ? null : end };
    }

    private static CodeByteRange Bytes(string value)
    {
        var parts = value.Split(':');
        if (parts.Length != 2 || !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var end))
            throw new CliException("invalid_span", 2);
        return new() { Start = start, End = end };
    }

    internal static void ValidatePagination(bool all, int maximumPages, string format)
    {
        if (maximumPages is < 1 or > 10000) throw new CliException("invalid_page_limit", 2);
        if (all && format != "jsonl") throw new CliException("all_requires_jsonl", 2);
    }

    internal static Task<int> PresentAsync<T>(string command, T result, Func<T, byte[]> serialize, ResultPolicy policy,
        CliOutput output, bool allowPartial, CancellationToken ct) => output.WriteAsync(command,
            json => json.WriteRawValue(serialize(result)), ct, exitCode: allowPartial && policy.ExitCode == 7 ? 0 : policy.ExitCode,
            outcome: policy.Outcome, pagination: policy.Pageable ? policy.WritePagination : null, text: writer =>
            {
                writer.WriteLine($"{command}: {policy.Outcome}");
                TextPresentation.Read(writer, result!);
                if (policy.Continuation is { } cursor) writer.WriteLine($"Continuation: {TextPresentation.Safe(cursor)}");
            });

    private static async Task<CommandClient> OpenAsync(ParseResult parsed, Option<string?> selectedProfile, ProfileStore profiles, Option<int> timeout, CancellationToken ct)
    {
        var selected = await profiles.ResolveAsync(parsed.GetValue(selectedProfile), ct).ConfigureAwait(false);
        return await ClientFactory.OpenAsync(selected, profiles, new() { RequestTimeout = TimeSpan.FromSeconds(parsed.GetValue(timeout)) }, ct).ConfigureAwait(false);
    }

    private static Command Group(RootCommand root, string name)
    {
        var command = new Command(name);
        root.Subcommands.Add(command);
        return command;
    }
}
