using System.Text;
using System.Text.Json;
using Corfedo.Client.Models;
using Corfedo.Client.Serialization;
using Corfedo.Cli.Commands;
using Corfedo.Cli.Authentication;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;
using Xunit;

namespace Corfedo.Cli.Tests;

public sealed class CommandTests
{
    [Fact]
    public async Task Api_only_login_parses_its_url_and_optional_tenant_before_the_noninteractive_guard()
    {
        foreach (var constraints in new[] { Array.Empty<string>(), new[] { "--expected-tenant", TestData.Binding.TenantId.ToString("D") } })
        {
            using var stdout = new MemoryStream();
            Assert.Equal(3, await CliApplication.RunAsync(["auth", "login", "--api", "https://api.example/", "--non-interactive", "--format", "json", .. constraints],
                stdout, TextWriter.Null, TextWriter.Null));
            using var json = JsonDocument.Parse(stdout.ToArray());
            Assert.Equal("interaction_required", json.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Usage_errors_show_help_without_echoing_sensitive_arguments_or_expanding_response_files()
    {
        var path = Path.Combine(Path.GetTempPath(), "corfedo-cli-response-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(path, "version");
        try
        {
            foreach (var arguments in new[] { new[] { "@" + path }, new[] { "version", "--token", "secret-looking-argument" }, new[] { "schema" }, new[] { "auth", "--format", "json" }, new[] { "connection" }, new[] { "auth", "unknown" } })
            {
                using var stdout = new MemoryStream();
                using var stderr = new StringWriter();
                using var help = new StringWriter();
                Assert.Equal(2, await CliApplication.RunAsync(arguments, stdout, help, stderr));
                var text = help.ToString() + stderr.ToString();
                Assert.Contains("Usage:", text);
                Assert.DoesNotContain("secret-looking-argument", text);
                Assert.DoesNotContain(path, text);
                Assert.Equal(0, stdout.Length);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Default_version_is_readable_and_structured_output_is_explicit()
    {
        using var stdout = new MemoryStream();
        Assert.Equal(0, await CliApplication.RunAsync(["version"], stdout, TextWriter.Null, TextWriter.Null));
        var text = Encoding.UTF8.GetString(stdout.ToArray()).Replace("\r\n", "\n");
        Assert.StartsWith($"corfedo {CliVersion.Current} (", text);
        Assert.EndsWith($"{System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier})\n", text);
        stdout.SetLength(0);
        Assert.Equal(0, await CliApplication.RunAsync(["version", "--format", "json"], stdout, TextWriter.Null, TextWriter.Null));
        using var json = JsonDocument.Parse(stdout.ToArray());
        Assert.Equal(CliVersion.Current, json.RootElement.GetProperty("data").GetProperty("cliVersion").GetString());
        using var help = new StringWriter();
        Assert.Equal(0, await CliApplication.RunAsync(["version", "--help"], Stream.Null, help, TextWriter.Null));
        Assert.Contains("text", help.ToString()); Assert.Contains("jsonl", help.ToString());
        Assert.Contains("default: text", help.ToString());
    }

    [Fact]
    public async Task Text_search_shows_locations_snippets_and_partial_status_even_when_partial_is_allowed()
    {
        var page = new CodeSearchPage { Status = CodeSearchStatus.Partial, Continuation = "next-page", Results =
            [new CodeFileSearchResult { Repository = TestData.Repository, RepositoryId = 7, Path = "src/search.cs", Revision = TestData.Revision, ContentMatch = new()
                { Ranges = [new() { Start = 10, End = 30 }], Chunks = [new() { Bytes = new() { Start = 0, End = 24 },
                    Lines = new() { Start = 3, End = 4 }, Content = "search();\n\u001b[31muntrusted" }] } }] };
        using var stdout = new MemoryStream();
        Assert.Equal(0, await ReadCommands.PresentAsync("search", page, _ => throw new Exception("Text must not serialize JSON."),
            ResultPolicy.Search(page), new(stdout) { Text = true }, true, default));
        var text = Encoding.UTF8.GetString(stdout.ToArray());
        Assert.Contains("search: partial", text);
        Assert.Contains($"{TestData.Repository} src/search.cs @{TestData.Revision}", text); Assert.Contains("Lines 3..4", text);
        Assert.Contains("search();", text); Assert.Contains("Continuation: next-page", text);
        Assert.DoesNotContain('\u001b', text); Assert.Contains("\\u001b", text);
        Assert.DoesNotContain("schemaVersion", text);
        stdout.SetLength(0);
        var match = ((CodeFileSearchResult)page.Results[0]).ContentMatch!;
        match.Chunks[0].Content = new string('x', 6000); match.Chunks[0].Bytes.End = 6000;
        Assert.Equal(2, await ReadCommands.PresentAsync("search", page, CorfedoWire.Serialize, ResultPolicy.Search(page),
            new(stdout, 4096) { Text = true }, false, default));
        Assert.Contains("Output exceeds", Encoding.UTF8.GetString(stdout.ToArray()));
        Assert.DoesNotContain("src/search.cs", Encoding.UTF8.GetString(stdout.ToArray()));
    }

    [Fact]
    public async Task Text_search_shows_symbol_and_repository_results()
    {
        var symbols = new CodeSearchPage { Status = CodeSearchStatus.Complete, ResultType = CodeResultType.Symbol, Results =
            [new CodeSymbolSearchResult { Repository = TestData.Repository, RepositoryId = 7, Revision = TestData.Revision, Status = CodeReadStatus.Found,
                Path = "src/search.cs", Snippet = "Task SearchAsync()",
                Symbol = new() { Id = 3, Name = "SearchAsync", Kind = CodeSymbolKind.Method, Bytes = new() { Start = 0, End = 18 }, Lines = new() { Start = 4, End = 9 } } }] };
        var repositories = new CodeSearchPage { Status = CodeSearchStatus.Complete, ResultType = CodeResultType.Repository, Results =
            [new CodeRepositorySearchResult { RepositoryId = 7, Repository = "github.com/corfedo/other" }] };
        using var stdout = new MemoryStream();
        Assert.Equal(0, await ReadCommands.PresentAsync("search", symbols, CorfedoWire.Serialize, ResultPolicy.Search(symbols), new(stdout) { Text = true }, false, default));
        Assert.Equal(0, await ReadCommands.PresentAsync("search", repositories, CorfedoWire.Serialize, ResultPolicy.Search(repositories), new(stdout) { Text = true }, false, default));
        var text = Encoding.UTF8.GetString(stdout.ToArray());
        Assert.Contains($"{TestData.Repository} src/search.cs @{TestData.Revision}: Found", text);
        Assert.Contains("Method SearchAsync [lines 4..9]", text);
        Assert.Contains("Task SearchAsync()", text);
        Assert.Contains("\ngithub.com/corfedo/other\n", text.Replace("\r\n", "\n"));
    }

    // A type:symbol page counts the matching declarations, with + while the count is a lower bound, and continues like other pages.
    [Fact]
    public async Task Symbol_search_shows_declaration_total_and_continuation()
    {
        foreach (var complete in new[] { true, false })
        {
            var page = new CodeSearchPage { Status = CodeSearchStatus.Complete, ResultType = CodeResultType.Symbol, Continuation = "symbols-2",
                Results = [new CodeSymbolSearchResult { Repository = TestData.Repository, RepositoryId = 7, Revision = TestData.Revision,
                    Status = CodeReadStatus.Found, Path = "src/search.cs" }],
                DeclarationTotals = new() { Declarations = 1234, Complete = complete,
                    Repositories = [new() { RepositoryId = 7, Repository = TestData.Repository, Declarations = 1234 }] } };
            using var stdout = new MemoryStream();
            Assert.Equal(0, await ReadCommands.PresentAsync("search", page, CorfedoWire.Serialize, ResultPolicy.Search(page), new(stdout) { Text = true }, false, default));
            var text = Encoding.UTF8.GetString(stdout.ToArray()).Replace("\r\n", "\n");
            Assert.Contains($"1 matches on this page; 1234{(complete ? "" : "+")} declarations\n", text);
            Assert.Contains("Continuation: symbols-2", text);
            stdout.SetLength(0);
            Assert.Equal(0, await ReadCommands.PresentAsync("search", page, CorfedoWire.Serialize, ResultPolicy.Search(page), new(stdout), false, default));
            using var json = JsonDocument.Parse(stdout.ToArray());
            var totals = json.RootElement.GetProperty("data").GetProperty("declarationTotals");
            Assert.Equal("1234", totals.GetProperty("declarations").GetString());
            Assert.Equal(complete, totals.GetProperty("complete").GetBoolean());
            Assert.Equal("1234", totals.GetProperty("repositories")[0].GetProperty("declarations").GetString());
            Assert.Equal("symbols-2", json.RootElement.GetProperty("pagination").GetProperty("continuation").GetString());
        }
        var other = new CodeSearchPage { Status = CodeSearchStatus.Complete };
        using var plain = new MemoryStream();
        await ReadCommands.PresentAsync("search", other, CorfedoWire.Serialize, ResultPolicy.Search(other), new(plain) { Text = true }, false, default);
        Assert.Contains("0 matches on this page\n", Encoding.UTF8.GetString(plain.ToArray()).Replace("\r\n", "\n"));
    }

    // The query's texts that were not searched are named on their own line, quoted, and carried in JSON as received.
    [Fact]
    public async Task Search_names_texts_not_searched()
    {
        var page = new CodeSearchPage { Status = CodeSearchStatus.Complete, UnsearchedTexts = ["fn", "it\u001b"] };
        using var stdout = new MemoryStream();
        Assert.Equal(0, await ReadCommands.PresentAsync("search", page, CorfedoWire.Serialize, ResultPolicy.Search(page), new(stdout) { Text = true }, false, default));
        Assert.Contains("\nnot searched (only short or common words; quote to match exactly): \"fn\", \"it\\u001b\"\n",
            Encoding.UTF8.GetString(stdout.ToArray()).Replace("\r\n", "\n"));
        stdout.SetLength(0);
        Assert.Equal(0, await ReadCommands.PresentAsync("search", page, CorfedoWire.Serialize, ResultPolicy.Search(page), new(stdout), false, default));
        using var json = JsonDocument.Parse(stdout.ToArray());
        Assert.Equal(["fn", "it\u001b"], json.RootElement.GetProperty("data").GetProperty("unsearchedTexts").EnumerateArray().Select(text => text.GetString()));
        var none = new CodeSearchPage { Status = CodeSearchStatus.Complete };
        stdout.SetLength(0);
        await ReadCommands.PresentAsync("search", none, CorfedoWire.Serialize, ResultPolicy.Search(none), new(stdout) { Text = true }, false, default);
        Assert.DoesNotContain("not searched", Encoding.UTF8.GetString(stdout.ToArray()));
    }

    // --all delivers every symbol page in order with its totals and ends with the summary of an exhausted traversal.
    [Fact]
    public async Task Jsonl_traverses_symbol_pages()
    {
        async IAsyncEnumerable<CodeSearchPage> Pages()
        {
            await Task.Yield();
            foreach (var (path, next) in new[] { ("src/1.cs", "symbols-2"), ("src/2.cs", (string?)null) })
                yield return new() { Status = CodeSearchStatus.Complete, ResultType = CodeResultType.Symbol, Continuation = next,
                    Results = [new CodeSymbolSearchResult { Repository = TestData.Repository, RepositoryId = 7, Revision = TestData.Revision,
                        Status = CodeReadStatus.Found, Path = path }],
                    DeclarationTotals = new() { Declarations = 2, Complete = true } };
        }
        using var stdout = new MemoryStream();
        Assert.Equal(0, await PageOutput.WriteAsync("search", Pages(), CorfedoWire.Serialize, ResultPolicy.Search, null, new(stdout), false, default));
        var records = Encoding.UTF8.GetString(stdout.ToArray()).TrimEnd().Split('\n').Select(line => JsonDocument.Parse(line).RootElement).ToArray();
        Assert.Equal(3, records.Length);
        Assert.Equal(["src/1.cs", "src/2.cs"], records[..2].Select(record => record.GetProperty("data").GetProperty("results")[0].GetProperty("path").GetString()));
        Assert.All(records[..2], record => Assert.Equal("2", record.GetProperty("data").GetProperty("declarationTotals").GetProperty("declarations").GetString()));
        Assert.Equal("summary", records[2].GetProperty("recordType").GetString());
        Assert.Equal(2, records[2].GetProperty("data").GetProperty("pagesDelivered").GetInt32());
        Assert.True(records[2].GetProperty("pagination").GetProperty("exhausted").GetBoolean());
    }

    // A status this version does not know reads as partial, a result of an unknown kind shows its kind and JSON, and JSON output writes
    // the unknown values back as received.
    [Fact]
    public async Task Search_keeps_unknown_labels_and_kinds()
    {
        var page = CorfedoWire.ParseCodeSearchPage("""{"status":"degraded","results":[{"kind":"commit","sha":"abc"}]}"""u8.ToArray());
        using var stdout = new MemoryStream();
        Assert.Equal(7, await ReadCommands.PresentAsync("search", page, CorfedoWire.Serialize, ResultPolicy.Search(page), new(stdout) { Text = true }, false, default));
        var text = Encoding.UTF8.GetString(stdout.ToArray());
        Assert.Contains("1 matches on this page\n", text.Replace("\r\n", "\n"));
        Assert.Contains("""commit {"kind":"commit","sha":"abc"}""", text);
        Assert.Contains("search: partial", text);
        stdout.SetLength(0);
        Assert.Equal(7, await ReadCommands.PresentAsync("search", page, CorfedoWire.Serialize, ResultPolicy.Search(page), new(stdout), false, default));
        using var json = JsonDocument.Parse(stdout.ToArray());
        var data = json.RootElement.GetProperty("data");
        Assert.Equal("degraded", data.GetProperty("status").GetString());
        Assert.Equal("""{"kind":"commit","sha":"abc"}""", data.GetProperty("results")[0].GetRawText());
    }

    // A search request is the query text with scope and options; parsing happens before profile resolution.
    [Theory]
    [InlineData("search", "{\"query\":\"\\\"retry\\\" OR /back(off)?/ lang:csharp\"}", "profile_required")]
    [InlineData("search", "{\"query\":{\"kind\":\"text\",\"text\":\"x\"}}", null)]
    [InlineData("search", "{\"query\":\"x\",\"options\":{\"resultType\":\"symbol\"}}", null)]
    public async Task Search_requests_use_the_search_contract(string command, string request, string? expected)
    {
        var directory = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "corfedo-cli-profiles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(request));
            using var stdout = new MemoryStream();
            var code = await CliApplication.RunAsync([command, "--request", "-", "--format", "json"], stdout, TextWriter.Null, TextWriter.Null, stdin: stdin, profiles: new ProfileStore(directory));
            using var document = JsonDocument.Parse(stdout.ToArray());
            var error = document.RootElement.GetProperty("error").GetProperty("code").GetString();
            if (expected is not null) Assert.Equal(expected, error);
            else { Assert.Equal(2, code); Assert.NotEqual("profile_required", error); }
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Query_exclusivity_and_request_semantics_are_checked_before_profile_or_authentication()
    {
        foreach (var arguments in new[]
        {
            new[] { "search", "--query", "x", "--request", "-" },
            new[] { "read", "--request", "-" },
            new[] { "search", "--all", "--query", "x" },
            new[] { "read", TestData.Repository, "README.md", "--request", "-" },
            new[] { "read", TestData.Repository },
            new[] { "read", TestData.Repository, "README.md", "--lines", "0:" },
            new[] { "read", TestData.Repository, "README.md", "--lines", "3-4" },
            new[] { "read", TestData.Repository, "README.md", "--rev", "main" },
            new[] { "tree", TestData.Repository, "src/" },
            new[] { "chunks", TestData.Repository, "README.md", "--span", "9:3" },
            new[] { "outline", TestData.Repository, "README.md", "--all" }
        })
        {
            using var stdin = new MemoryStream("{}"u8.ToArray());
            using var stdout = new MemoryStream();
            Assert.Equal(2, await CliApplication.RunAsync([.. arguments, "--format", "json"], stdout, TextWriter.Null, TextWriter.Null, stdin: stdin));
            using var document = JsonDocument.Parse(stdout.ToArray());
            Assert.NotEqual("profile_required", document.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Search_takes_case_and_result_type_only_in_the_query()
    {
        foreach (var arguments in new[] { new[] { "search", "--query", "x", "--case", "yes" }, new[] { "search", "--query", "x", "--result-type", "symbol" } })
            Assert.Equal(2, await CliApplication.RunAsync(arguments, Stream.Null, TextWriter.Null, TextWriter.Null));
    }

    [Fact]
    public async Task Default_profile_changes_do_not_rebind_captured_profiles_and_local_removal_keeps_api_key()
    {
        var directory = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "corfedo-cli-profiles-" + Guid.NewGuid().ToString("N"));
        var profiles = new ProfileStore(directory);
        Directory.CreateDirectory(directory);
        var key = Path.Combine(directory, "consumer-key.json");
        await File.WriteAllTextAsync(key, "synthetic-provisioned-key");
        try
        {
            await profiles.MutateAsync((config, _) =>
            {
                config.Profiles.Add(new() { Name = "A", Kind = "api-key", ApiBaseUri = TestData.Binding.ApiBaseUri, ApiKey = TestData.ApiKey, KeyFile = key });
                config.Profiles.Add(new() { Name = "B", Kind = "api-key", ApiBaseUri = TestData.Binding.ApiBaseUri, ApiKey = TestData.ApiKey with { ClientConnectionId = Guid.NewGuid() }, KeyFile = key });
                config.DefaultProfile = "A";
                return Task.CompletedTask;
            }, default);
            var captured = await profiles.ResolveAsync(null, default);
            using var stdout = new MemoryStream();
            Assert.Equal(0, await CliApplication.RunAsync(["profile", "use", "B"], stdout, TextWriter.Null, TextWriter.Null, profiles: profiles));
            Assert.Equal("B", (await profiles.ResolveAsync(null, default)).Name);
            Assert.Equal("A", captured.Name);
            Assert.Equal(TestData.ApiKey, captured.ApiKey);
            stdout.SetLength(0);
            Assert.Equal(0, await CliApplication.RunAsync(["profile", "remove", "B", "--local-only", "--yes", "--format", "json"], stdout, TextWriter.Null, TextWriter.Null, profiles: profiles));
            Assert.Equal("synthetic-provisioned-key", await File.ReadAllTextAsync(key));
            using var document = JsonDocument.Parse(stdout.ToArray());
            Assert.False(document.RootElement.GetProperty("data").GetProperty("remoteRevocationAttempted").GetBoolean());
            var configText = await File.ReadAllTextAsync(Path.Combine(directory, "profiles.json"));
            Assert.DoesNotContain("accessToken", configText); Assert.DoesNotContain("refreshToken", configText);
            stdout.SetLength(0);
            Assert.Equal(10, await CliApplication.RunAsync(["auth", "disconnect", "--profile", "A", "--yes", "--format", "json"], stdout,
                TextWriter.Null, TextWriter.Null, profiles: profiles));
            using var disconnect = JsonDocument.Parse(stdout.ToArray());
            Assert.False(disconnect.RootElement.GetProperty("data").GetProperty("remoteRevocationConfirmed").GetBoolean());
            Assert.False(disconnect.RootElement.GetProperty("data").GetProperty("localCredentialsDeleted").GetBoolean());
            Assert.Equal("A", (await profiles.ResolveAsync("A", default)).Name);
            Assert.True(File.Exists(key));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Login_commit_preserves_other_profiles_and_rechecks_an_alias_claimed_during_authentication()
    {
        var directory = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "corfedo-cli-login-" + Guid.NewGuid().ToString("N"));
        var profiles = new ProfileStore(directory);
        var created = new CliProfile { Name = "work", Kind = "api-key", ApiBaseUri = TestData.Binding.ApiBaseUri, ApiKey = TestData.ApiKey, KeyFile = "/consumer-key" };
        try
        {
            Assert.Empty((await profiles.ReadAsync(default)).Profiles);
            await ProfileConnections.SaveAsync(profiles, created with { Name = "other" }, null, null, default);
            await ProfileConnections.SaveAsync(profiles, created, null, null, default);
            var error = await Assert.ThrowsAsync<CliException>(() => ProfileConnections.SaveAsync(profiles,
                created with { ApiKey = TestData.ApiKey with { ClientConnectionId = Guid.NewGuid() } }, null, null, default));
            Assert.Equal("profile_exists", error.Code);
            var config = await profiles.ReadAsync(default);
            Assert.Equal(2, config.Profiles.Count);
            Assert.Equal("other", config.DefaultProfile);
            Assert.Equal(TestData.ApiKey, config.Profiles.Single(profile => profile.Name == "work").ApiKey);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Normal_cursor_is_success_but_partial_without_cursor_is_not_exhausted_even_when_allowed()
    {
        using var stdout = new MemoryStream();
        var normal = new CodeSearchPage { Status = CodeSearchStatus.Complete, Continuation = "next" };
        Assert.Equal(0, await ReadCommands.PresentAsync("search", normal, CorfedoWire.Serialize, ResultPolicy.Search(normal), new(stdout), false, default));
        using (var document = JsonDocument.Parse(stdout.ToArray()))
        {
            Assert.Equal("complete", document.RootElement.GetProperty("outcome").GetString());
            Assert.False(document.RootElement.GetProperty("pagination").GetProperty("exhausted").GetBoolean());
        }
        foreach (var allowed in new[] { false, true })
        {
            stdout.SetLength(0);
            var partial = new CodeSearchPage { Status = CodeSearchStatus.Partial };
            Assert.Equal(allowed ? 0 : 7, await ReadCommands.PresentAsync("search", partial, CorfedoWire.Serialize, ResultPolicy.Search(partial), new(stdout), allowed, default));
            using var document = JsonDocument.Parse(stdout.ToArray());
            Assert.Equal("partial", document.RootElement.GetProperty("outcome").GetString());
            Assert.False(document.RootElement.GetProperty("pagination").GetProperty("exhausted").GetBoolean());
        }
    }

    [Fact]
    public async Task Jsonl_output_limit_keeps_last_delivered_cursor_and_emits_terminal_summary()
    {
        using var stdout = new MemoryStream();
        var fetched = 0;
        async IAsyncEnumerable<CodeSearchPage> Pages()
        {
            await Task.Yield(); fetched++;
            yield return new() { Status = CodeSearchStatus.Complete, Continuation = "after-first" };
            fetched++;
            yield return new() { Status = CodeSearchStatus.Complete, Continuation = "after-undelivered", Results =
                [new CodeFileSearchResult { Repository = TestData.Repository, RepositoryId = 7, Path = "file.cs", Revision = TestData.Revision, ContentMatch = new()
                    { Ranges = [new() { Start = 0, End = 1 }], Chunks = [new() { Bytes = new() { Start = 0, End = 6000 },
                        Lines = new() { Start = 1, End = 1 }, Content = new string('x', 6000) }] } }] };
            fetched++;
            yield return new() { Status = CodeSearchStatus.Complete };
        }
        Assert.Equal(7, await PageOutput.WriteAsync("search", Pages(), CorfedoWire.Serialize, ResultPolicy.Search, "initial", new(stdout, 4096), false, default));
        var lines = Encoding.UTF8.GetString(stdout.ToArray()).TrimEnd().Split('\n');
        Assert.Equal(2, lines.Length); Assert.Equal(2, fetched); Assert.True(stdout.Length <= 4096);
        using var summary = JsonDocument.Parse(lines[1]);
        Assert.Equal("summary", summary.RootElement.GetProperty("recordType").GetString());
        Assert.Equal(1, summary.RootElement.GetProperty("data").GetProperty("pagesDelivered").GetInt32());
        Assert.Equal("after-first", summary.RootElement.GetProperty("pagination").GetProperty("continuation").GetString());
        Assert.True(summary.RootElement.GetProperty("pagination").GetProperty("stoppedByClientLimit").GetBoolean());
    }

    [Fact]
    public async Task Jsonl_terminal_summary_distinguishes_invocation_deadline_from_user_cancellation()
    {
        foreach (var timedOut in new[] { false, true })
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            async IAsyncEnumerable<CodeSearchPage> Interrupted()
            {
                await Task.Delay(Timeout.Infinite, cancelled.Token);
                yield return new() { Status = CodeSearchStatus.Complete };
            }
            using var stdout = new MemoryStream();
            Assert.Equal(timedOut ? 6 : 130, await PageOutput.WriteAsync("search", Interrupted(), CorfedoWire.Serialize,
                ResultPolicy.Search, "resume", new(stdout), false, cancelled.Token,
                userCancellation: timedOut ? default : cancelled.Token, deadlineCancellation: timedOut ? cancelled.Token : default));
            using var summary = JsonDocument.Parse(stdout.ToArray());
            Assert.Equal("summary", summary.RootElement.GetProperty("recordType").GetString());
            Assert.Equal(timedOut ? "deadline_exceeded" : "cancelled", summary.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal("resume", summary.RootElement.GetProperty("pagination").GetProperty("continuation").GetString());
        }
    }
}
