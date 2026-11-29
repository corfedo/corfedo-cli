using System.Net;
using System.Text;
using System.Text.Json;
using Corfedo.Client;
using Corfedo.Client.Models;
using Corfedo.Cli.Contexts;
using Corfedo.Cli.Profiles;
using Xunit;

namespace Corfedo.Cli.Tests;

public sealed class ContextCommandTests : IDisposable
{
    private static readonly Guid Mine = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly Guid Shared = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private readonly string directory = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "corfedo-cli-contexts-" + Guid.NewGuid().ToString("N"));
    private readonly ProfileStore profiles;
    private readonly FakeContexts contexts = new();

    public ContextCommandTests()
    {
        profiles = new(directory);
        profiles.MutateAsync((config, _) =>
        {
            config.Profiles.Add(new() { Name = "ci", Kind = "api-key", ApiBaseUri = TestData.Binding.ApiBaseUri, ApiKey = TestData.ApiKey, KeyFile = "/consumer-key" });
            config.DefaultProfile = "ci";
            return Task.CompletedTask;
        }, default).GetAwaiter().GetResult();
    }

    public void Dispose() => Directory.Delete(directory, true);

    [Fact]
    public async Task List_shows_owner_and_counts_and_json_keeps_the_wire_spelling()
    {
        var (exit, stdout, _) = await RunAsync(["contexts", "list"]);
        Assert.Equal(0, exit);
        Assert.Equal($"payments\tYours\t1 repository\t{Mine}\npayments\tWorkspace\t3 repositories, 2 you cannot read\t{Shared}\n", stdout);

        using var envelope = JsonDocument.Parse((await RunAsync(["contexts", "list", "--format", "json"])).Stdout);
        var first = envelope.RootElement.GetProperty("data").GetProperty("contexts")[1];
        Assert.Equal("workspace", first.GetProperty("owner").GetString());
        Assert.Equal("9", first.GetProperty("revision").GetString());
    }

    // The CLI's own JSON context reads and writes an owner label this version does not know as received.
    [Fact]
    public void Json_keeps_an_owner_label_this_version_does_not_know()
    {
        var context = Context(Mine, ContextOwner.Personal, 1, 1) with { Owner = new("team") };
        var json = JsonSerializer.Serialize(context, ContextJson.Default.SavedContext);
        Assert.Contains("\"owner\":\"team\"", json);
        var read = JsonSerializer.Deserialize(json, ContextJson.Default.SavedContext)!;
        Assert.Equal(("team", (ContextOwner?)null), (read.Owner.Label, read.Owner.Known));
    }

    [Fact]
    public async Task Names_resolve_to_your_context_first_and_workspace_selects_the_workspace_one()
    {
        Assert.Equal(Mine, await ContextCommands.ResolveAsync(contexts, "PAYMENTS", false, default));
        Assert.Equal(Shared, await ContextCommands.ResolveAsync(contexts, "payments", true, default));
        Assert.Equal(Guid.Empty, await ContextCommands.ResolveAsync(contexts, Guid.Empty.ToString(), false, default));
        var missing = await RunAsync(["contexts", "show", "billing"]);
        Assert.Equal(5, missing.Exit);
        Assert.Contains("No context with this name", missing.Stderr);

        var (exit, stdout, _) = await RunAsync(["contexts", "show", "payments", "--workspace"]);
        Assert.Equal(0, exit);
        Assert.Contains("Owner: Workspace\n", stdout);
        Assert.Contains("Repositories: 3 (2 you cannot read)\n", stdout);
        Assert.Contains("acme/api\tunavailable\t42\n", stdout);
    }

    [Fact]
    public async Task Create_sends_ids_and_names_and_rejects_patterns_before_connecting()
    {
        var (exit, stdout, _) = await RunAsync(["contexts", "create", "billing", "--workspace", "--description", "Billing services",
            "--repo", "acme/api", "--repo-id", "42"]);
        Assert.Equal(0, exit);
        Assert.StartsWith("Created billing\tWorkspace", stdout);
        var request = Assert.Single(contexts.Created);
        Assert.Equal((ContextOwner.Workspace, "Billing services"), (request.Owner, request.Description));
        Assert.Equal(42, Assert.IsType<RepositoryIdSelector>(request.Repositories![0]).RepositoryId);
        Assert.Equal("acme/api", Assert.IsType<RepositoryNameSelector>(request.Repositories[1]).Name);

        var pattern = await RunAsync(["contexts", "create", "web", "--repo", "acme/web-*"]);
        Assert.Equal(2, pattern.Exit);
        Assert.Contains("exact name or ID", pattern.Stderr);
        Assert.Equal(1, contexts.Opened);
    }

    [Fact]
    public async Task Change_and_delete_send_the_revision_just_read_and_report_conflicts()
    {
        Assert.Equal(0, (await RunAsync(["contexts", "change", "payments", "--add", "acme/web", "--remove-id", "42", "--description", "",
            "--remove-inaccessible"])).Exit);
        var (id, change) = Assert.Single(contexts.Changed);
        Assert.Equal((Mine, 4UL, "", true), (id, change.Revision, change.Description, change.RemoveInaccessible));
        Assert.Equal("acme/web", Assert.IsType<RepositoryNameSelector>(Assert.Single(change.Add!)).Name);
        Assert.Equal(42, Assert.IsType<RepositoryIdSelector>(Assert.Single(change.Remove!)).RepositoryId);

        Assert.Equal(2, (await RunAsync(["contexts", "change", "payments"])).Exit);
        Assert.Equal(2, (await RunAsync(["contexts", "delete", "payments"])).Exit);
        Assert.Equal(0, (await RunAsync(["contexts", "delete", "payments", "--workspace", "--yes"])).Exit);
        Assert.Equal((Shared, 9UL), Assert.Single(contexts.Deleted));

        contexts.Failure = TestData.ClientFailure(CorfedoFailure.InvalidRequest, "changeContext", HttpStatusCode.Conflict, "conflict");
        var conflict = await RunAsync(["contexts", "change", "payments", "--name", "renamed"]);
        Assert.Equal(2, conflict.Exit);
        Assert.Contains("It changed meanwhile", conflict.Stderr);
        Assert.Single(contexts.Changed);
    }

    private async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string[] args)
    {
        using var stdout = new MemoryStream();
        using var stderr = new StringWriter();
        var exit = await CliApplication.RunAsync(args, stdout, TextWriter.Null, stderr, default, profiles,
            contexts: (_, _, _) => { contexts.Opened++; return Task.FromResult(new ContextSession(contexts)); });
        return (exit, Encoding.UTF8.GetString(stdout.ToArray()), stderr.ToString());
    }

    private static SavedContext Context(Guid id, ContextOwner owner, ulong revision, int count, int? inaccessible = null) => new()
    {
        ContextId = id, Name = "payments", Owner = owner, Revision = revision, CreatedAt = DateTimeOffset.UnixEpoch, ChangedAt = DateTimeOffset.UnixEpoch,
        RepositoryCount = count, InaccessibleCount = inaccessible, Manageable = true
    };

    private sealed class FakeContexts : IContextClient
    {
        internal int Opened;
        internal Exception? Failure;
        internal readonly List<CreateSavedContext> Created = [];
        internal readonly List<(Guid, ChangeSavedContext)> Changed = [];
        internal readonly List<(Guid, ulong)> Deleted = [];
        private readonly SavedContext[] all = [Context(Mine, ContextOwner.Personal, 4, 1), Context(Shared, ContextOwner.Workspace, 9, 3, 2)];

        public Task<SavedContextList> ListAsync(CancellationToken ct) => Task.FromResult(new SavedContextList { Contexts = all });
        public Task<SavedContextDetail> GetAsync(Guid contextId, CancellationToken ct) => Task.FromResult(new SavedContextDetail
        {
            Context = all.Single(x => x.ContextId == contextId),
            Repositories = [new() { RepositoryId = 42, Name = "acme/api", Provider = "github", ForgeHost = "github.com", Status = ContextRepositoryStatus.Unavailable }]
        });
        public Task<SavedContext> CreateAsync(CreateSavedContext request, CancellationToken ct)
        {
            Created.Add(request);
            return Task.FromResult(Context(Guid.NewGuid(), request.Owner, 1, request.Repositories?.Count ?? 0) with { Name = request.Name });
        }
        public Task<SavedContext> ChangeAsync(Guid contextId, ChangeSavedContext request, CancellationToken ct)
        {
            if (Failure is not null) throw Failure;
            Changed.Add((contextId, request));
            return Task.FromResult(all.Single(x => x.ContextId == contextId));
        }
        public Task DeleteAsync(Guid contextId, ulong revision, CancellationToken ct) { Deleted.Add((contextId, revision)); return Task.CompletedTask; }
    }
}
