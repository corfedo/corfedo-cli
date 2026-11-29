using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Cli;
using Corfedo.Cli.Authentication;
using Corfedo.Cli.Profiles;
using Corfedo.Cli.Tests;
using Corfedo.Client.Authentication;
using Microsoft.IdentityModel.Tokens;

internal static class NativeDpopScenarios
{
    internal static async Task RunAsync()
    {
        var path = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "corfedo-proof-native-" + Guid.NewGuid().ToString("N"));
        var profiles = new ProfileStore(path);
        var tag = DpopKeyReference.NewTag(TestData.Binding.ApiBaseUri, "native-auto");
        using (var automatic = CredentialStores.CreateProofKey(profiles, tag))
        {
            try { Verify(automatic.Key); Console.WriteLine("Automatic proof-key kind: " + automatic.Reference.Kind); }
            finally { CredentialStores.DeleteProofKey(profiles, automatic.Reference); }
        }
        var session = HumanSession.For(profiles, new() { Kind = NativeStore.Kind, Tag = tag });
        CliProfile? profile = null;
        try
        {
            var first = await Login(false);
            profile = first.Profile;
            using (var reopened = CredentialStores.OpenProofKey(profiles, profile.DpopKey!)) Verify(reopened);
            using (var output = new MemoryStream())
            {
                if (await CliApplication.RunAsync(["auth", "status", "--profile", "native", "--format", "json"], output,
                    TextWriter.Null, TextWriter.Null, profiles: profiles) != 0) throw new Exception("Status failed.");
                using var status = JsonDocument.Parse(output.ToArray());
                if (status.RootElement.GetProperty("data").GetProperty("proofKeyKind").GetString() != NativeStore.Kind)
                    throw new Exception("Status did not report the stored proof-key kind.");
            }
            var old = profile.DpopKey!;
            var replacement = await Login(true);
            profile = replacement.Profile;
            if (old == profile.DpopKey) throw new Exception("Replacement reused its proof key.");
            RequireMissing(profiles, old);
            using (var key = CredentialStores.OpenProofKey(profiles, profile.DpopKey!)) Verify(key);
            CredentialStores.DeleteProofKey(profiles, profile.DpopKey!);
            try { await session.AcquireAsync(profile, new(), default); throw new Exception("Missing key was accepted."); }
            catch (CliException error) when (error.Code == "reauthorization_required") { }
            if ((await session.StatusAsync(profile.Binding!, default)) is not { State: CorfedoSessionState.ReauthorizationRequired, AccessToken: null, RefreshToken: null })
                throw new Exception("Missing key did not quarantine the session.");
            profile = (await Login(true)).Profile;
            await ProfileConnections.LogoutAsync(profiles, "native", default, session);
            await ProfileConnections.LogoutAsync(profiles, "native", default, session);
            RequireMissing(profiles, profile.DpopKey!);
            if (await session.StatusAsync(profile.Binding!, default) is not null) throw new Exception("Logout retained its session record.");
            Console.WriteLine($"Native proof keys passed ({NativeStore.Kind}): ES256, reopening, login, replacement, missing-key quarantine and idempotent logout.");
        }
        finally
        {
            if (profile is not null) await session.ForgetAsync(profile, default);
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        Task<ProfileLoginResult> Login(bool replace) => HumanLogin.RunAsync(
            new(TestData.Binding.ApiBaseUri, "native", replace, false, null, null, TimeSpan.FromSeconds(30)), profiles, default, session,
            (options, _, _) => Task.FromResult(new CorfedoCredentials { Binding = TestData.Binding with { ClientConnectionId = Guid.NewGuid() },
                AccessToken = "synthetic-native-access", RefreshToken = "synthetic-native-refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), ProofKey = options.ProofKey }),
            keyTag => NativeStore.CreateProofKey(profiles, keyTag));
    }
    private static void Verify(CorfedoProofKey key)
    {
        var jwk = key.PublicJwk;
        using var verifier = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256,
            Q = new() { X = Base64UrlEncoder.DecodeBytes(jwk.X), Y = Base64UrlEncoder.DecodeBytes(jwk.Y) } });
        var data = "es256-qualification"u8.ToArray();
        if (jwk.D is not null || !verifier.VerifyData(data, key.Sign(data), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new Exception("ES256 proof failed.");
    }
    private static void RequireMissing(ProfileStore profiles, DpopKeyReference reference)
    {
        try { using var unexpected = CredentialStores.OpenProofKey(profiles, reference); throw new Exception("Deleted key reopened."); }
        catch (CliException error) when (error.Code == "reauthorization_required") { }
    }
}
