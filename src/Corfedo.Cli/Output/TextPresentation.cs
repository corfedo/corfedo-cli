using System.Text;
using Corfedo.Client.Models;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Output;

internal static class TextPresentation
{
    // Repository content and server strings must not execute terminal control sequences.
    internal static string Safe(string? value) => string.Concat((value ?? "").Select(character =>
        char.IsControl(character) && character is not ('\n' or '\t') ? $"\\u{(int)character:x4}" : character.ToString()));

    internal static string Error(string code) => code switch
    {
        "request_or_arguments_required" => "Provide the command's arguments or --request. See --help.",
        "request_excludes_arguments" => "--request carries the whole request; omit the other arguments. See --help.",
        "invalid_lines" => "--lines takes START:END or START: with 1-based line numbers.",
        "invalid_span" => "--span takes START:END byte offsets.",
        "repository_not_found" => "No repository with this name is available. Run corfedo repositories list.",
        "ambiguous_repository" => "Several repositories have this name; use a canonical name.",
        "all_requires_jsonl" => "--all requires --format jsonl.",
        "profile_required" => "Select a profile with --profile, or set a default with corfedo profile use NAME.",
        "profile_exists" => "Profile already exists. Use --profile NAME --replace to reauthenticate an existing human profile.",
        "profile_changed" => "Profile changed during login. Credentials were not replaced; run login again.",
        "credential_cleanup_pending" => "Profile metadata was removed, but credential cleanup could not be confirmed.",
        "api_key_logout_unsupported" => "ApiKey credentials are supplied by the consumer. Use profile remove NAME --local-only --yes to forget the key-file reference.",
        "profile_not_found" => "Profile not found. Run corfedo profile list.",
        "remote_revocation_unconfirmed" => "Remote revocation is unavailable. Local credentials are retained. To forget them locally, use corfedo profile remove NAME --local-only --yes.",
        "output_limit_exceeded" => "Output exceeds --max-output-bytes. Increase the limit or request a smaller result.",
        "interaction_required" => "Browser sign-in requires interaction. Use a API-key profile for unattended commands.",
        "release_unavailable" => "No CLI release is available yet.",
        "installation_not_managed" => "This binary cannot update itself. Install Corfedo using install.sh first.",
        "reference_unavailable" => "Not found. It may have been deleted, or you cannot see it.",
        "reauthorization_required" => "Sign in again with corfedo auth login --profile NAME --replace.",
        "missing_scope" => "This sign-in or API key does not allow this. Sign in again with corfedo auth login --profile NAME --replace and keep the permission checked. Or use an API key with that capability.",
        "conflict" => "It changed meanwhile, or the name is already taken. Check it and try again.",
        "context_not_found" => "No context with this name. Run corfedo contexts list.",
        "invalid_package" => "Name a package as ECOSYSTEM/NAME, for example npm/react.",
        "invalid_ecosystem" => "Unknown ecosystem. See --help for the ecosystems.",
        "invalid_option_value" => "An option has a value it does not accept. See --help.",
        "context_repository_pattern" => "A context lists repositories by exact name or ID. Patterns such as * are not accepted.",
        "nothing_to_change" => "Name at least one change. See corfedo contexts change --help.",
        "conversation_busy" => "The conversation is still answering an earlier message. Wait for it to finish and try again.",
        "client_message_conflict" => "A different message was already sent with this message ID.",
        "other_source" => "This conversation was started outside the API and cannot be continued here.",
        "profile_unavailable" => "The AI profile set for API access is not available to you. Ask a workspace administrator.",
        "spending_limit_reached" => "The AI spending limit is reached.",
        "stream_failed" => "The answer stream failed. Run corfedo conversations show ID to see the result.",
        "run_failed" => "The run ended without an answer.",
        "conversation_and_continue" => "Use either --conversation or --continue.",
        "no_previous_conversation" => "This profile has no previous conversation. Ask without --continue first.",
        "json_requires_jsonl" => "--json streams JSON lines and cannot be combined with another --format.",
        _ => "Error: " + code.Replace('_', ' ') + "."
    };

    internal static void Profile(TextWriter writer, CliProfile profile)
    {
        writer.WriteLine($"Profile: {Safe(profile.Name)} ({Safe(profile.Kind)})");
        writer.WriteLine($"API: {Safe(profile.ApiBaseUri.ToString())}");
        writer.WriteLine($"Tenant: {profile.Binding?.TenantId ?? profile.ApiKey!.TenantId}");
        writer.WriteLine($"Client: {Safe(profile.Binding?.ClientId ?? profile.ApiKey!.ClientId)}");
    }

    internal static void Read(TextWriter writer, object result)
    {
        switch (result)
        {
            case ConnectionInfo connection:
                writer.WriteLine($"Tenant: {connection.TenantId}\nClient: {Safe(connection.ClientId)}\nConnection: {connection.ClientConnectionId}\nExpires: {connection.ExpiresAt:O}");
                writer.WriteLine($"Repositories: {Name(connection.RepositorySelection.Mode)} ({connection.RepositorySelection.Count})");
                break;
            case RepositoryPage page:
                if (page.Repositories.Count == 0) writer.WriteLine("No repositories.");
                foreach (var item in page.Repositories) writer.WriteLine(Header(item.Name, null, item.Revision));
                break;
            case ScopeNameSuggestions suggestions:
                if (suggestions.Matches.Count == 0) writer.WriteLine("No scope matches.");
                foreach (var match in suggestions.Matches)
                    writer.WriteLine(match switch { RepositoryNameSuggestion repository => $"Repository {repository.RepositoryId}\t{Safe(repository.Name)}", ContextNameSuggestion context => $"Context {context.ContextId}\t{Safe(context.Name)}", OwnerNameSuggestion owner => $"Owner\t{Safe(owner.Name)} ({owner.RepositoryCount} {(owner.RepositoryCount == 1 ? "repository" : "repositories")})", UnknownScopeNameSuggestion other => Unknown(other.Kind, other.Json), _ => throw new InvalidOperationException() });
                break;
            case CodeSearchPage page:
                // A type:symbol page counts the declarations the query matches; the count is a lower bound until it is complete.
                writer.WriteLine($"{page.Results.Count} matches on this page" + (page.DeclarationTotals is { } totals
                    ? $"; {totals.Declarations}{(totals.Complete ? "" : "+")} declarations" : ""));
                if (page.UnsearchedTexts.Count > 0)
                    writer.WriteLine("not searched (only short or common words; quote to match exactly): "
                        + string.Join(", ", page.UnsearchedTexts.Select(text => $"\"{Safe(text)}\"")));
                foreach (var row in page.Results)
                {
                    switch (row)
                    {
                        case CodeRepositorySearchResult repo:
                            writer.WriteLine(Safe(repo.Repository));
                            break;
                        case CodeFileSearchResult file:
                            writer.WriteLine(Header(file.Repository, file.Path, file.Revision));
                            if (file.ContentMatch is { } match)
                            {
                                foreach (var chunk in match.Chunks) Chunk(writer, chunk);
                                if (match.RangesTruncated) writer.WriteLine("Match ranges truncated.");
                                if (match.ChunksTruncated) writer.WriteLine("Source chunks truncated.");
                            }
                            break;
                        case CodeSymbolSearchResult symbol:
                            writer.WriteLine($"{Header(symbol.Repository, symbol.Path, symbol.Revision)}: {Name(symbol.Status)}");
                            if (symbol.Symbol is { } declaration) Symbol(writer, declaration);
                            if (symbol.Snippet is { } snippet) writer.WriteLine(Safe(snippet));
                            break;
                        case UnknownCodeSearchResult other:
                            writer.WriteLine(Unknown(other.Kind, other.Json));
                            break;
                        default: throw new CliException("contract_incompatible", 8);
                    }
                }
                break;
            case CodeFileResult file:
                writer.WriteLine(Header(file.Repository, file.Path, file.Revision));
                writer.Write($"{Name(file.Status)}{Current(file.CurrentRevision)}");
                if (file.Lines is { } range) writer.Write($"; lines {range.Start}..{range.End} of {file.LineCount}");
                writer.WriteLine($"{(file.Truncated ? "; truncated" : "")}{(file.LastLinePartial ? "; last line partial" : "")}");
                if (file.Content.Length != 0) writer.WriteLine(Safe(Encoding.UTF8.GetString(file.Content)));
                break;
            case CodeTreePage tree:
                writer.WriteLine(Header(tree.Repository, null, tree.Revision));
                writer.WriteLine($"{tree.Entries.Count} entries; {Name(tree.Status)}{Current(tree.CurrentRevision)}");
                foreach (var entry in tree.Entries) writer.WriteLine($"{Safe(entry.Path)}{(entry.Directory ? "/" : $" ({entry.SizeBytes} bytes)")}");
                break;
            case CodeSymbolPage page:
                writer.WriteLine(Header(page.Repository, page.Path, page.Revision));
                writer.WriteLine($"{page.Symbols.Count} symbols; {Name(page.Status)}{Current(page.CurrentRevision)}");
                foreach (var symbol in page.Symbols) Symbol(writer, symbol);
                break;
            case CodeSymbolLookupPage page:
                writer.WriteLine($"{page.Matches.Count} symbol matches{(page.HasMore ? "; more available" : "")}");
                foreach (var match in page.Matches)
                {
                    writer.WriteLine($"{Header(match.Repository, match.Path, match.Revision)}: {Name(match.Status)}");
                    if (match.Symbol is { } symbol) Symbol(writer, symbol);
                    if (match.Snippet is { } snippet) writer.WriteLine(Safe(snippet));
                }
                break;
            case CodeChunkResult chunks:
                writer.WriteLine(Header(chunks.Repository, chunks.Path, chunks.Revision));
                writer.WriteLine($"{chunks.Chunks.Count} chunks; {Name(chunks.Status)}{Current(chunks.CurrentRevision)}{(chunks.Truncated ? "; truncated" : "")}");
                foreach (var chunk in chunks.Chunks) Chunk(writer, chunk);
                break;
            case CodeCompletions completions:
                writer.WriteLine($"{completions.Suggestions.Count} suggestions{(completions.HasMore ? "; more available" : "")}");
                foreach (var suggestion in completions.Suggestions) writer.WriteLine(Safe(suggestion));
                break;
            default: throw new InvalidOperationException("Missing result text presentation.");
        }
    }

    // A known value by its member name, such as Found; a label this version does not know as received.
    private static string Name<T>(Open<T> value) where T : struct, Enum => value.Known?.ToString() ?? Safe(value.Label);
    // A value of a kind this version does not know: its kind and its JSON as received.
    private static string Unknown(string kind, System.Text.Json.JsonElement json) => $"{Safe(kind)} {Safe(json.GetRawText())}";

    // Addressed results start with "repo path @revision"; lines are 1-based and inclusive.
    private static string Header(string repository, string? path, string? revision) =>
        Safe(repository) + (string.IsNullOrEmpty(path) ? "" : " " + Safe(path)) + (revision is null ? "" : " @" + Safe(revision));
    private static string Current(string? revision, string label = "current revision") => revision is null ? "" : $"; {label} {Safe(revision)}";
    private static void Chunk(TextWriter writer, CodeSourceChunk chunk) => writer.WriteLine($"Lines {chunk.Lines.Start}..{chunk.Lines.End}\n{Safe(chunk.Content)}");
    private static void Symbol(TextWriter writer, CodeSymbol symbol) => writer.WriteLine($"{Name(symbol.Kind)} {Safe(symbol.Name)} [lines {symbol.Lines.Start}..{symbol.Lines.End}]");
}
