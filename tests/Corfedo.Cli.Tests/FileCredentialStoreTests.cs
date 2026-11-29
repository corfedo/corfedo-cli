using System.Runtime.Versioning;
using System.Security.Cryptography;
using Corfedo.Client.Authentication;
using Corfedo.Cli.Authentication;
using Corfedo.Cli.Authentication.Linux;
using Corfedo.Cli.Profiles;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Corfedo.Cli.Tests;

/// <summary>Runs only on Linux, where the file store is used.</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute() { if (!OperatingSystem.IsLinux()) Skip = "The file credential store is used on Linux."; }
}

[SupportedOSPlatform("linux")]
public sealed class FileCredentialStoreTests : IDisposable
{
    private const UnixFileMode UserOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private readonly string directory = Path.Combine(Path.GetTempPath(), "corfedo-cli-files-" + Guid.NewGuid().ToString("N"));
    private readonly ProfileStore profiles;
    private readonly FileCredentialStore store;

    public FileCredentialStoreTests()
    {
        profiles = new(directory);
        store = new(profiles, Path.Combine(directory, "session-locks"));
    }

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }

    [LinuxFact]
    public async Task Records_are_replaced_whole_survive_reopening_and_stay_user_only()
    {
        await using (var transaction = await store.AcquireAsync(TestData.Binding))
        {
            Assert.Null(await transaction.ReadAsync());
            await transaction.WriteAsync(new() { Binding = TestData.Binding, State = CorfedoSessionState.RefreshPending });
            await transaction.WriteAsync(Ready("replacement-access"));
        }
        await using (var reopened = await store.AcquireAsync(TestData.Binding))
            Assert.Equal(Ready("replacement-access"), await reopened.ReadAsync());
        var sessions = Path.Combine(directory, "sessions");
        var file = Assert.Single(Directory.GetFiles(sessions));
        Assert.Equal(UserOnly, File.GetUnixFileMode(file));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(sessions));
        await using (var deleting = await store.AcquireAsync(TestData.Binding))
        {
            await deleting.DeleteAsync();
            await deleting.DeleteAsync();
            Assert.Null(await deleting.ReadAsync());
        }
        Assert.Empty(Directory.GetFiles(sessions));
    }

    [LinuxFact]
    public async Task A_held_session_excludes_another_transaction_until_released()
    {
        var held = await store.AcquireAsync(TestData.Binding);
        using (var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await store.AcquireAsync(TestData.Binding, limit.Token));
        await using (var other = await store.AcquireAsync(TestData.Binding with { ClientConnectionId = Guid.NewGuid() })) { }
        await held.DisposeAsync();
        await using var next = await store.AcquireAsync(TestData.Binding);
    }

    [LinuxFact]
    public async Task Linked_or_shared_files_are_refused()
    {
        await using (var transaction = await store.AcquireAsync(TestData.Binding)) await transaction.WriteAsync(Ready("access"));
        var file = Directory.GetFiles(Path.Combine(directory, "sessions")).Single();
        File.SetUnixFileMode(file, UserOnly | UnixFileMode.GroupRead);
        await using (var shared = await store.AcquireAsync(TestData.Binding))
            Assert.Equal("credential_store_unavailable", (await Assert.ThrowsAsync<CliException>(async () => await shared.ReadAsync())).Code);
        var target = Path.Combine(directory, "elsewhere.json");
        File.Move(file, target);
        File.SetUnixFileMode(target, UserOnly);
        File.CreateSymbolicLink(file, target);
        await using (var linked = await store.AcquireAsync(TestData.Binding))
            Assert.Equal("credential_store_unavailable", (await Assert.ThrowsAsync<CliException>(async () => await linked.ReadAsync())).Code);
    }

    [LinuxFact]
    public async Task Refresh_journalling_and_settlement_persist_through_the_file_store()
    {
        using var key = CorfedoProofKey.CreateInMemory();
        await using (var transaction = await store.AcquireAsync(TestData.Binding))
        {
            await transaction.WriteAsync(Ready("old-access") with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(5) });
            var verified = await HumanSession.AcquireAsync(TestData.Binding, transaction, new(), default, key,
                async (credentials, _) =>
                {
                    await using var observer = await new FileCredentialStore(profiles, Path.Combine(directory, "other-locks")).AcquireAsync(TestData.Binding);
                    Assert.Equal(CorfedoSessionState.RefreshPending, (await observer.ReadAsync())!.State);
                    return credentials with { AccessToken = "new-access", RefreshToken = "new-refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
                },
                (credentials, _) => Task.FromResult(credentials));
            Assert.Equal("new-access", verified.AccessToken);
        }
        await using var reopened = await store.AcquireAsync(TestData.Binding);
        Assert.Equal(CorfedoSessionState.Ready, (await reopened.ReadAsync())!.State);
    }

    [LinuxFact]
    public void Proof_keys_reopen_sign_and_are_deleted()
    {
        var tag = DpopKeyReference.NewTag(TestData.Binding.ApiBaseUri, "files");
        using var created = FileCredentialStore.CreateProofKey(profiles, tag);
        Assert.Equal("file", created.Reference.Kind);
        var file = Path.Combine(directory, "proof-keys", tag + ".key");
        Assert.Equal(UserOnly, File.GetUnixFileMode(file));
        using (var reopened = FileCredentialStore.OpenProofKey(profiles, created.Reference))
        {
            Assert.Equal(created.Key.PublicJwk.X, reopened.PublicJwk.X);
            Assert.Null(reopened.PublicJwk.D);
            var data = "file-proof"u8.ToArray();
            using var verifier = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256,
                Q = new() { X = Base64UrlEncoder.DecodeBytes(reopened.PublicJwk.X), Y = Base64UrlEncoder.DecodeBytes(reopened.PublicJwk.Y) } });
            Assert.True(verifier.VerifyData(data, reopened.Sign(data), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }
        FileCredentialStore.DeleteProofKey(profiles, created.Reference);
        FileCredentialStore.DeleteProofKey(profiles, created.Reference);
        Assert.Equal("reauthorization_required", Assert.Throws<CliException>(() => FileCredentialStore.OpenProofKey(profiles, created.Reference)).Code);
        Assert.Equal("invalid_profile_config", Assert.Throws<CliException>(() => FileCredentialStore.OpenProofKey(profiles,
            created.Reference with { Tag = "../" + tag })).Code);
    }

    private static CorfedoSessionRecord Ready(string access) => new()
    {
        Binding = TestData.Binding, State = CorfedoSessionState.Ready, AccessToken = access, RefreshToken = "refresh",
        ExpiresAt = DateTimeOffset.UnixEpoch.AddYears(60)
    };
}
