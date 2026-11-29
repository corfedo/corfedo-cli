using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Client;
using Corfedo.Client.Models;
using Corfedo.Client.Serialization;
using Corfedo.Cli.Commands;
using Corfedo.Cli.Output;
using Xunit;

namespace Corfedo.Cli.Tests;

public sealed class ReadCommandTests
{
    [Fact]
    public void Positional_addresses_and_options_build_the_api_requests()
    {
        Same("""{"repository":"github.com/corfedo/corfedo-cli","path":"src/a.cs","lines":{"start":3,"end":4}}""",
            CorfedoWire.Serialize(ReadCommands.ReadFile(TestData.Repository, "src/a.cs", null, "3:4", null)));
        Same($$"""{"repository":"corfedo/corfedo-cli","path":"src/a.cs","revision":"{{TestData.Revision}}","lines":{"start":3},"maximumBytes":512}""",
            CorfedoWire.Serialize(ReadCommands.ReadFile("corfedo/corfedo-cli", "src/a.cs", TestData.Revision, "3:", 512)));
        Same("""{"repository":"github.com/corfedo/corfedo-cli","directory":""}""",
            CorfedoWire.Serialize(ReadCommands.Tree(TestData.Repository, null, null)));
        Same("""{"repository":"github.com/corfedo/corfedo-cli","directory":"src","revision":"0123456"}""",
            CorfedoWire.Serialize(ReadCommands.Tree(TestData.Repository, "src", "0123456")));
        Same("""{"name":"SearchAsync","match":"exact","caseSensitive":true,"options":{}}""", CorfedoWire.Serialize(ReadCommands.Symbols("SearchAsync", null, null, null)));
        Same("""
            {"name":"Search","match":"contains","kind":"method","scope":{"repositories":[
              {"kind":"name","name":"corfedo/corfedo-cli"},{"kind":"glob","pattern":"github.com/corfedo/*"}],"excludedRepositories":[]},
             "caseSensitive":true,"options":{}}
            """, CorfedoWire.Serialize(ReadCommands.Symbols("Search", SymbolNameMatch.Contains, CodeDeclarationKind.Method,
                ["corfedo/corfedo-cli", "github.com/corfedo/*"])));
        Same("""{"repository":"github.com/corfedo/corfedo-cli","path":"src/a.cs","spans":[{"start":"0","end":"10"},{"start":"20","end":"24"}]}""",
            CorfedoWire.Serialize(ReadCommands.Chunks(TestData.Repository, "src/a.cs", ["0:10", "20:24"], null)));
    }

    // Scope lookup text names each match's kind; an owner shows its repository count.
    [Fact]
    public async Task Scope_lookup_text_lists_owners_with_their_repository_count()
    {
        var page = new ScopeNameSuggestions { Matches = [new OwnerNameSuggestion { Name = "acme", RepositoryCount = 12 },
            new OwnerNameSuggestion { Name = "acme/platform", RepositoryCount = 1 }] };
        using var stdout = new MemoryStream();
        Assert.Equal(0, await ReadCommands.PresentAsync("scope lookup", page, CorfedoWire.Serialize, new("complete", 0), new(stdout) { Text = true }, false, default));
        Assert.Contains("Owner\tacme (12 repositories)\nOwner\tacme/platform (1 repository)\n", Encoding.UTF8.GetString(stdout.ToArray()).Replace("\r\n", "\n"));
    }

    // A tree or symbol page whose build is no longer served names the current revision and exits 5 without entries.
    [Fact]
    public async Task Stale_pages_report_the_current_revision()
    {
        const string current = "fedcba9876543210fedcba9876543210fedcba98";
        var file = new CodeFileResult { Status = CodeReadStatus.Stale, Repository = TestData.Repository, Path = "src/a.cs", CurrentRevision = current };
        var tree = new CodeTreePage { Status = CodeReadStatus.Stale, Repository = TestData.Repository, CurrentRevision = current };
        using var stdout = new MemoryStream();
        Assert.Equal(5, await ReadCommands.PresentAsync("read", file, CorfedoWire.Serialize, ResultPolicy.File(file), new(stdout) { Text = true }, false, default));
        Assert.Equal(5, await ReadCommands.PresentAsync("tree", tree, CorfedoWire.Serialize, ResultPolicy.Tree(tree), new(stdout) { Text = true }, false, default));
        var text = Encoding.UTF8.GetString(stdout.ToArray()).Replace("\r\n", "\n");
        Assert.Contains($"read: stale\n{TestData.Repository} src/a.cs\nStale; current revision {current}\n", text);
        Assert.Contains($"tree: stale\n{TestData.Repository}\n0 entries; Stale; current revision {current}\n", text);
        stdout.SetLength(0);
        Assert.Equal(5, await ReadCommands.PresentAsync("tree", tree, CorfedoWire.Serialize, ResultPolicy.Tree(tree), new(stdout), false, default));
        using var envelope = JsonDocument.Parse(stdout.ToArray());
        Assert.Equal("stale", envelope.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(current, envelope.RootElement.GetProperty("data").GetProperty("currentRevision").GetString());
        Assert.Equal(JsonValueKind.Null, envelope.RootElement.GetProperty("pagination").GetProperty("continuation").ValueKind);
    }

    // context names saved contexts only (contexts …), search is the one search command, and ask sends no AI profile: the profile set
    // for API access answers.
    [Theory]
    [InlineData("grep", "--query", "x")]
    [InlineData("discover", "--query", "x")]
    [InlineData("explain", "github.com/corfedo/corfedo-search", "src")]
    [InlineData("context", "github.com/corfedo/corfedo-search")]
    [InlineData("ask", "q", "--profile-id", "00000000-0000-0000-0000-000000000001")]
    public async Task Removed_commands_and_options_are_usage_errors(params string[] arguments)
    {
        using var error = new StringWriter();
        Assert.NotEqual(0, await CliApplication.RunAsync(arguments, Stream.Null, TextWriter.Null, error));
        Assert.NotEmpty(error.ToString());
    }

    [Theory]
    [InlineData("read")] [InlineData("tree")] [InlineData("outline")] [InlineData("symbols")] [InlineData("chunks")]
    [InlineData("search")]
    public async Task Help_names_no_internal_identity(string command)
    {
        using var help = new StringWriter();
        Assert.Equal(0, await CliApplication.RunAsync([command, "--help"], Stream.Null, help, TextWriter.Null));
        var text = help.ToString();
        Assert.Contains("Usage:", text);
        foreach (var term in new[] { "build", "attempt", "partition", "ordinal", "snapshot", "pin" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Ambiguous_repository_is_a_usage_error_naming_the_candidates()
    {
        var error = TestData.ClientFailure(CorfedoFailure.InvalidRequest, "readCodeFile", HttpStatusCode.BadRequest, "ambiguous_repository",
            ["github.com/corfedo/corfedo-cli", "gitlab.example/corfedo/corfedo-cli"]);
        Assert.Equal(("ambiguous_repository", 2), ResultPolicy.Failure(error));
        Assert.Equal(("repository_not_found", 5), ResultPolicy.Failure(TestData.ClientFailure(CorfedoFailure.ReferenceUnavailable,
            "readCodeFile", HttpStatusCode.NotFound, "repository_not_found")));
        using var stdout = new MemoryStream();
        Assert.Equal(2, await new CliOutput(stdout).WriteAsync("read", null, default, "ambiguous_repository", 2, sdkError: error));
        using var envelope = JsonDocument.Parse(stdout.ToArray());
        var failure = envelope.RootElement.GetProperty("error");
        Assert.Equal("ambiguous_repository", failure.GetProperty("serverCode").GetString());
        Assert.Equal(["github.com/corfedo/corfedo-cli", "gitlab.example/corfedo/corfedo-cli"],
            failure.GetProperty("candidates").EnumerateArray().Select(candidate => candidate.GetString()));
        using var stderr = new StringWriter();
        Assert.Equal(2, await new CliOutput(Stream.Null, errorOutput: stderr) { Text = true }.WriteAsync("read", null, default, "ambiguous_repository", 2, sdkError: error));
        Assert.Contains("Candidates: github.com/corfedo/corfedo-cli, gitlab.example/corfedo/corfedo-cli", stderr.ToString());
    }

    private static void Same(string expected, byte[] actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)), Encoding.UTF8.GetString(actual));
}
