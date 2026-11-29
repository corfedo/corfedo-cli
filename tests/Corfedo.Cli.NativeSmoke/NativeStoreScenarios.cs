using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Cli.Authentication;
using Corfedo.Cli.Profiles;
using Corfedo.Client.Authentication;
using Corfedo.Cli;
using Corfedo.Cli.Tests;

internal static class NativeStoreScenarios
{
    internal static async Task<bool> RunAsync(string[] arguments)
    {
        if (arguments.Length == 0 || arguments[0] is not ("--native-store" or "--lock-check" or "--state-check" or "--reader-check" or "--symlink-check")) return false;
        var directory = arguments[1];
        var profiles = new ProfileStore(directory);
        var binding = TestData.Binding with { ClientConnectionId = arguments.Length > 2 ? Guid.Parse(arguments[2]) : Guid.NewGuid() };
        var reference = new DpopKeyReference { Kind = NativeStore.Kind, Tag = DpopKeyReference.Prefix
            + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(binding.ClientConnectionId.ToString("D")))) };
        var store = CredentialStores.Sessions(profiles, reference);
        var profile = new CliProfile { Name = "native", Kind = "human", ApiBaseUri = binding.ApiBaseUri, Binding = binding, DpopKey = reference };
        if (arguments[0] == "--symlink-check")
        {
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, "managed-profiles");
            var link = Path.Combine(directory, "linked-profiles");
            Directory.CreateDirectory(target);
            Directory.CreateSymbolicLink(link, target);
            try
            {
                await new ProfileStore(link).MutateAsync((_, _) => Task.CompletedTask, default);
                throw new Exception("Symlinked profile root was unexpectedly accepted.");
            }
            catch (CliException error) when (error.Code == "profile_store_unavailable")
            { Console.WriteLine("Symlink probe confirmed: linked profile roots are rejected."); }
            finally { Directory.Delete(link); Directory.Delete(target); }
            return true;
        }
        if (arguments[0] == "--reader-check")
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var snapshot = await HumanSession.For(profiles, reference).AcquireAsync(profile, new(), limit.Token);
            using var snapshotKey = snapshot.ProofKey;
            if (snapshot.AccessToken != "synthetic-native-access") throw new Exception("Reader snapshot changed.");
            return true;
        }
        if (arguments[0] == "--lock-check")
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            try { await using var unexpected = await store.AcquireAsync(binding, limit.Token); throw new Exception("Cross-process lock was bypassed."); }
            catch (OperationCanceledException) when (limit.IsCancellationRequested) { return true; }
        }
        if (arguments[0] == "--state-check")
        {
            await using var transaction = await store.AcquireAsync(binding);
            var record = await transaction.ReadAsync();
            if (record is not { State: CorfedoSessionState.VerificationPending, RefreshToken: "synthetic-native-refresh" })
                throw new Exception("Replacement did not survive process reopening.");
            await transaction.WriteAsync(record with { State = CorfedoSessionState.Ready });
            return true;
        }

        using var proofKey = NativeStore.CreateProofKey(profiles, reference.Tag);
        try
        {
            await using (var transaction = await store.AcquireAsync(binding))
            {
                if (await transaction.ReadAsync() is not null) throw new Exception("Qualification identity is occupied.");
                await transaction.WriteAsync(new() { Binding = binding, State = CorfedoSessionState.RefreshPending });
                if ((await transaction.ReadAsync())?.State != CorfedoSessionState.RefreshPending) throw new Exception("Pending write failed.");
                await Child("--lock-check");
                await transaction.WriteAsync(new()
                {
                    Binding = binding, State = CorfedoSessionState.VerificationPending,
                    AccessToken = "synthetic-native-access", RefreshToken = "synthetic-native-refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
                });
            }
            await Child("--state-check");
            await using (var reopened = await store.AcquireAsync(binding))
                if ((await reopened.ReadAsync())?.State != CorfedoSessionState.Ready) throw new Exception("Settled state did not survive reopening.");
            var snapshot = await HumanSession.For(profiles, reference).AcquireAsync(profile, new(), default);
            await Child("--reader-check");
            using var snapshotKey = snapshot.ProofKey;
            if (snapshot.AccessToken != "synthetic-native-access") throw new Exception("Captured reader snapshot changed.");
            var failedProfile = Path.Combine(directory, "profile-write-failure");
            Directory.CreateDirectory(Path.Combine(failedProfile, "profiles.json"));
            var failedBinding = binding with { ClientConnectionId = Guid.NewGuid() };
            using var failedKey = NativeStore.CreateProofKey(profiles, DpopKeyReference.NewTag(binding.ApiBaseUri, "failed"));
            try
            {
                await ProfileConnections.SaveAsync(new ProfileStore(failedProfile),
                    new() { Name = "failed", Kind = "human", ApiBaseUri = failedBinding.ApiBaseUri, Binding = failedBinding, DpopKey = failedKey.Reference },
                    new() { Binding = failedBinding, AccessToken = "synthetic-access", RefreshToken = "synthetic-refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) },
                    HumanSession.For(profiles, failedKey.Reference), default);
                throw new Exception("Profile write failure was accepted.");
            }
            catch (IOException) { }
            await using (var failed = await store.AcquireAsync(failedBinding))
                if (await failed.ReadAsync() is not null) throw new Exception("Profile write failure left orphan credentials.");
            Directory.Delete(failedProfile, recursive: true);
            Console.WriteLine($"Native store passed ({CredentialStores.Describe(reference)}): pending/replacement/reopening, refresh exclusion and parallel reader snapshots.");
        }
        finally
        {
            await using var transaction = await store.AcquireAsync(binding);
            await transaction.DeleteAsync();
            CredentialStores.DeleteProofKey(profiles, reference);
        }
        return true;

        async Task Child(string mode)
        {
            var start = new ProcessStartInfo(arguments.Length > 3 ? arguments[3] : Environment.ProcessPath!) { UseShellExecute = false };
            start.ArgumentList.Add(mode); start.ArgumentList.Add(directory); start.ArgumentList.Add(binding.ClientConnectionId.ToString("D"));
            using var process = Process.Start(start) ?? throw new Exception("Native process did not start.");
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException) when (limit.IsCancellationRequested)
            {
                process.Kill();
                throw new TimeoutException("Native child did not finish: " + mode);
            }
            catch { process.Kill(); throw; }
            if (process.ExitCode != 0) throw new Exception("Native child qualification failed.");
        }
    }
}

/// <summary>The store under qualification: the software Keychain key on macOS, and on Linux the store named by CORFEDO_NATIVE_STORE.</summary>
internal static class NativeStore
{
    internal static string Kind => OperatingSystem.IsMacOS() ? "softwareKeychain"
        : Environment.GetEnvironmentVariable("CORFEDO_NATIVE_STORE") switch
        {
            "file" => "file", "secretService" => "secretService",
            _ => throw new InvalidOperationException("Set CORFEDO_NATIVE_STORE to file or secretService.")
        };

    /// <summary>Creates a key through login's own store selection and requires that it chose the store under qualification.</summary>
    internal static StoredDpopKey CreateProofKey(ProfileStore profiles, string tag)
    {
        if (OperatingSystem.IsMacOS()) return MacOSDpopKeyStore.Create(tag, softwareOnly: true);
        var key = CredentialStores.CreateProofKey(profiles, tag);
        if (key.Reference.Kind == Kind) return key;
        CredentialStores.DeleteProofKey(profiles, key.Reference);
        key.Dispose();
        throw new Exception($"Login chose {key.Reference.Kind} instead of {Kind}.");
    }
}
