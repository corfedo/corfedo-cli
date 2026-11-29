using System.Text.Json;
using Corfedo.Client;
using Corfedo.Client.Authentication;
using Corfedo.Cli.Authentication;
using Corfedo.Cli.Profiles;
using Xunit;

namespace Corfedo.Cli.Tests;

public sealed class LoginLifecycleTests
{
    private static string DirectoryPath() => Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "corfedo-cli-login-" + Guid.NewGuid().ToString("N"));
    private static CorfedoCredentials Credentials(ConnectionBinding? binding = null) => new()
    { Binding = binding ?? TestData.Binding, AccessToken = "verified-access", RefreshToken = "verified-refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };

    [Fact]
    public async Task Login_on_a_previous_workspace_address_reports_that_the_workspace_moved()
    {
        var directory = DirectoryPath(); var profiles = new ProfileStore(directory); var session = new HumanSession(new Store(), deleteProofKey: _ => { });
        try
        {
            var moved = TestData.Binding with { Issuer = "https://renamed.corfedo.example/", Resource = "https://renamed.corfedo.example/api" };
            var result = await HumanLogin.RunAsync(new(TestData.Binding.ApiBaseUri, null, false, false, null, null, TimeSpan.FromSeconds(30)),
                profiles, default, session, (options, _, _) => Task.FromResult(Credentials(moved) with { ProofKey = options.ProofKey }), CreateKey, _ => { });
            Assert.True(result.WorkspaceMoved);
            Assert.Equal(TestData.Binding.ApiBaseUri, result.Profile.ApiBaseUri);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Login_requests_every_capability_and_leaves_the_choice_to_the_consent_page()
    {
        var directory = DirectoryPath(); var profiles = new ProfileStore(directory); var session = new HumanSession(new Store(), deleteProofKey: _ => { });
        try
        {
            IReadOnlyList<string>? scopes = null;
            await HumanLogin.RunAsync(new(TestData.Binding.ApiBaseUri, null, false, false, null, null, TimeSpan.FromSeconds(30)),
                profiles, default, session, (options, _, _) =>
                {
                    scopes = options.Scopes;
                    return Task.FromResult(Credentials() with { ProofKey = options.ProofKey });
                }, CreateKey, _ => { });
            Assert.Equal(new[]
            {
                "corfedo:ai:invoke", "corfedo:repositories:code:read", "corfedo:repositories:dependencies:read", "corfedo:repositories:security:read",
                "corfedo:tenant:contexts:read", "corfedo:tenant:contexts:write", "corfedo:tenant:workspace-contexts:write", "offline_access"
            }, scopes!.Order(StringComparer.Ordinal));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Api_only_login_names_a_default_profile_and_local_logout_is_idempotent_without_forgetting_binding()
    {
        var directory = DirectoryPath(); var profiles = new ProfileStore(directory); var store = new Store(); var session = new HumanSession(store, deleteProofKey: _ => { });
        try
        {
            var result = await HumanLogin.RunAsync(new(TestData.Binding.ApiBaseUri, null, false, false, null, null, TimeSpan.FromSeconds(30)),
                profiles, default, session, (options, _, _) =>
                {
                    Assert.Equal(HumanLogin.DefaultClientId, options.ClientId); Assert.Null(options.TenantId);
                    return Task.FromResult(Credentials() with { ProofKey = options.ProofKey });
                }, CreateKey, _ => { });
            Assert.Equal("default", result.Profile.Name); Assert.False(result.CleanupPending); Assert.False(result.WorkspaceMoved);
            Assert.Equal(TestData.Binding, (await profiles.ResolveAsync(null, default)).Binding);
            Assert.Single(store.Records);
            await ProfileConnections.LogoutAsync(profiles, null, default, session);
            await ProfileConnections.LogoutAsync(profiles, null, default, session);
            Assert.Empty(store.Records);
            Assert.Equal(TestData.Binding, (await profiles.ResolveAsync(null, default)).Binding);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Relogin_retains_old_credentials_until_commit_and_rejects_concurrent_profile_replacement()
    {
        var directory = DirectoryPath(); var profiles = new ProfileStore(directory); var store = new Store(); var session = new HumanSession(store, deleteProofKey: _ => { });
        var old = new CliProfile { Name = "primary", Kind = "human", ApiBaseUri = TestData.Binding.ApiBaseUri, Binding = TestData.Binding, DpopKey = TestData.DpopKey };
        // Re-login signs in with the CLI's client, not the client the profile was created with.
        var replacement = old with { Binding = old.Binding! with { ClientConnectionId = Guid.NewGuid(), ClientId = HumanLogin.DefaultClientId } };
        try
        {
            await ProfileConnections.SaveAsync(profiles, old, Credentials(), session, default);
            var result = await HumanLogin.RunAsync(new(old.Binding!.ApiBaseUri, "primary", true, false, null, null, TimeSpan.FromSeconds(30)),
                profiles, default, session, (options, _, _) =>
                {
                    Assert.Equal(old.Binding!.TenantId, options.TenantId);
                    Assert.Equal(HumanLogin.DefaultClientId, options.ClientId);
                    Assert.Single(store.Records);
                    Assert.Equal("verified-refresh", store.Records[old.Binding!].RefreshToken);
                    return Task.FromResult(Credentials(replacement.Binding) with { ProofKey = options.ProofKey });
                }, CreateKey, _ => { });
            Assert.Equal(replacement with { DpopKey = result.Profile.DpopKey }, result.Profile);
            replacement = result.Profile;
            Assert.False(store.Records.ContainsKey(old.Binding!)); Assert.Single(store.Records);
            var concurrent = replacement with { Binding = replacement.Binding! with { ClientConnectionId = Guid.NewGuid() } };
            var error = await Assert.ThrowsAsync<CliException>(() => HumanLogin.RunAsync(new(old.Binding!.ApiBaseUri, "primary", true, false, null, null, TimeSpan.FromSeconds(30)),
                profiles, default, session, async (options, _, _) =>
                {
                    await profiles.MutateAsync((config, _) => { config.Profiles[0] = concurrent; return Task.CompletedTask; }, default);
                    return Credentials(old.Binding! with { ClientConnectionId = Guid.NewGuid() }) with { ProofKey = options.ProofKey };
                }, CreateKey, _ => { }));
            Assert.Equal("profile_changed", error.Code);
            Assert.Equal(concurrent, await profiles.ResolveAsync("primary", default));
            Assert.Single(store.Records); // The rejected replacement was never saved.
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Failed_profile_publication_preserves_the_original_error_when_credential_cleanup_also_fails()
    {
        var directory = DirectoryPath(); var profiles = new ProfileStore(directory); var store = new Store { FailDelete = true }; var session = new HumanSession(store, deleteProofKey: _ => { });
        Directory.CreateDirectory(Path.Combine(directory, "profiles.json")); // Metadata destination cannot be published.
        try
        {
            var error = await Assert.ThrowsAsync<IOException>(() => ProfileConnections.SaveAsync(profiles,
                new() { Name = "primary", Kind = "human", ApiBaseUri = TestData.Binding.ApiBaseUri, Binding = TestData.Binding, DpopKey = TestData.DpopKey }, Credentials(), session, default));
            Assert.Equal(true, error.Data["corfedoCleanupPending"]);
            Assert.Single(store.Records);
            Assert.Empty((await profiles.ReadAsync(default)).Profiles);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Null_profile_entries_are_invalid_configuration_and_not_internal_errors()
    {
        var directory = DirectoryPath(); var profiles = new ProfileStore(directory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "profiles.json");
        await File.WriteAllTextAsync(path, "{\"profiles\":[null]}");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            var error = await Assert.ThrowsAsync<CliException>(() => profiles.ReadAsync(default));
            Assert.Equal("invalid_profile_config", error.Code);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Failed_sign_in_deletes_the_new_key_and_saves_no_credentials()
    {
        var directory = DirectoryPath(); var profiles = new ProfileStore(directory); var store = new Store();
        var session = new HumanSession(store); DpopKeyReference? created = null; DpopKeyReference? deleted = null;
        try
        {
            var expected = new CliException("authentication_required", 3);
            var error = await Assert.ThrowsAsync<CliException>(() => HumanLogin.RunAsync(
                new(TestData.Binding.ApiBaseUri, "failed", false, false, null, null, TimeSpan.FromSeconds(30)), profiles, default, session,
                (options, _, _) => { Assert.NotNull(options.ProofKey); throw expected; },
                tag => { var key = CreateKey(tag); created = key.Reference; return key; }, reference => deleted = reference));
            Assert.Same(expected, error); Assert.NotNull(created); Assert.Equal(created, deleted);
            Assert.Empty(store.Records); Assert.Empty((await profiles.ReadAsync(default)).Profiles);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private static StoredDpopKey CreateKey(string tag) => new(new() { Tag = tag, Kind = "softwareKeychain" }, CorfedoProofKey.CreateInMemory());

    private sealed class Store : ICorfedoSessionStore
    {
        internal readonly Dictionary<ConnectionBinding, CorfedoSessionRecord> Records = [];
        internal bool FailDelete;
        public ValueTask<ICorfedoSessionTransaction> AcquireAsync(ConnectionBinding binding, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<ICorfedoSessionTransaction>(new Transaction(this, binding));
        private sealed class Transaction(Store store, ConnectionBinding binding) : ICorfedoSessionTransaction
        {
            public ValueTask<CorfedoSessionRecord?> ReadAsync(CancellationToken cancellationToken = default)
                => ValueTask.FromResult(store.Records.GetValueOrDefault(binding));
            public ValueTask WriteAsync(CorfedoSessionRecord record, CancellationToken cancellationToken = default)
            { store.Records[binding] = record; return ValueTask.CompletedTask; }
            public ValueTask DeleteAsync(CancellationToken cancellationToken = default)
            { if (store.FailDelete) throw new CliException("credential_store_unavailable", 9); store.Records.Remove(binding); return ValueTask.CompletedTask; }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
