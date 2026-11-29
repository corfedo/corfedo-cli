using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Corfedo.Client;
using Corfedo.Cli.Authentication;
using Corfedo.Cli.Composition;
using Corfedo.Cli.Profiles;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Corfedo.Cli.Tests;

public sealed class ApiKeyConfigurationTests
{
    private static string DirectoryPath() => Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "corfedo-cli-api-key-" + Guid.NewGuid().ToString("N"));
    private static string WriteKey(string directory)
    {
        Directory.CreateDirectory(directory);
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = ec.ExportParameters(true);
        var jwk = JsonWebKeyConverter.ConvertFromSecurityKey(new ECDsaSecurityKey(ec));
        var kid = Base64UrlEncoder.Encode(jwk.ComputeJwkThumbprint());
        var path = Path.Combine(directory, "key.json");
        File.WriteAllText(path, $$"""{"type":"corfedo_api_key","apiBaseUri":"{{TestData.Binding.ApiBaseUri}}","clientId":"{{TestData.Binding.ClientId}}","clientConnectionId":"{{TestData.Binding.ClientConnectionId}}","tenantId":"{{TestData.Binding.TenantId}}","actorId":"{{TestData.Binding.ActorId}}","key":{"kty":"EC","crv":"P-256","kid":"{{kid}}","x":"{{Base64UrlEncoder.Encode(key.Q.X!)}}","y":"{{Base64UrlEncoder.Encode(key.Q.Y!)}}","d":"{{Base64UrlEncoder.Encode(key.D!)}}"} }""");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    [Fact]
    public async Task Key_file_checks_reject_permissions_links_and_invalid_keys()
    {
        var directory = DirectoryPath(); var path = WriteKey(directory);
        try
        {
            Assert.Equal(43, (await ClientFactory.ReadKeyAsync(path, default)).KeyId.Length);
            var relative = await Assert.ThrowsAsync<CliException>(() => ClientFactory.ReadKeyAsync("relative.json", default));
            Assert.Equal(("key_store_unavailable", 9), (relative.Code, relative.ExitCode));
            var link = Path.Combine(directory, "link.json"); File.CreateSymbolicLink(link, path);
            Assert.Equal("key_store_unavailable", (await Assert.ThrowsAsync<CliException>(() => ClientFactory.ReadKeyAsync(link, default))).Code);
            if (!OperatingSystem.IsWindows())
            {
                foreach (var bit in new[] { UnixFileMode.GroupRead, UnixFileMode.GroupWrite, UnixFileMode.GroupExecute, UnixFileMode.OtherRead, UnixFileMode.OtherWrite, UnixFileMode.OtherExecute })
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | bit);
                    Assert.Equal("key_store_unavailable", (await Assert.ThrowsAsync<CliException>(() => ClientFactory.ReadKeyAsync(path, default))).Code);
                }
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            File.WriteAllText(path, "{\"secret\":\"input-never-echoed\"}");
            var invalid = await Assert.ThrowsAsync<CliException>(() => ClientFactory.ReadKeyAsync(path, default));
            Assert.Equal(("invalid_api_key", 2), (invalid.Code, invalid.ExitCode));
            Assert.DoesNotContain("input-never-echoed", invalid.ToString());
            File.WriteAllBytes(path, new byte[65537]);
            Assert.Equal("key_store_unavailable", (await Assert.ThrowsAsync<CliException>(() => ClientFactory.ReadKeyAsync(path, default))).Code);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Configure_persists_only_identity_and_each_command_checks_it()
    {
        var directory = DirectoryPath(); var path = WriteKey(directory); var profiles = new ProfileStore(directory);
        try
        {
            var calls = 0;
            var (profile, moved) = await ApiKeyConfiguration.RunAsync(new("api-key", path, TimeSpan.FromSeconds(30)), profiles, default,
                (_, _) => { calls++; return Task.FromResult(TestData.Connection); });
            Assert.False(moved);
            Assert.Equal(1, calls); Assert.Null(profile.Binding); Assert.Equal(path, profile.KeyFile); Assert.Equal(TestData.ApiKey, profile.ApiKey);
            Assert.Equal(profile, await profiles.ResolveAsync("api-key", default));
            var text = await File.ReadAllTextAsync(Path.Combine(directory, "profiles.json"));
            Assert.DoesNotContain("issuer", text); Assert.DoesNotContain("accessToken", text); Assert.DoesNotContain("refreshToken", text);
            Assert.DoesNotContain((await ClientFactory.ReadKeyAsync(path, default)).KeyId, text);
            await using var command = await ClientFactory.OpenAsync(profile, profiles, new(), default, (_, _) => Task.FromResult(TestData.Connection));
            foreach (var info in new[] { TestData.Connection with { ClientId = "different" }, TestData.Connection with { TenantId = Guid.NewGuid() },
                TestData.Connection with { ActorId = Guid.NewGuid() }, TestData.Connection with { ClientConnectionId = Guid.NewGuid() },
                TestData.Connection with { Resource = "https://different.example/" },
                TestData.Connection with { Kind = "interactive" }, TestData.Connection with { DpopBound = false } })
            {
                var error = await Assert.ThrowsAsync<CliException>(() => ClientFactory.OpenAsync(profile, profiles, new(), default, (_, _) => Task.FromResult(info)));
                Assert.Equal(("connection_mismatch", 3), (error.Code, error.ExitCode));
            }
            Assert.Equal("profile_exists", (await Assert.ThrowsAsync<CliException>(() => ApiKeyConfiguration.RunAsync(
                new("api-key", "/missing", TimeSpan.FromSeconds(30)), profiles, default))).Code);
            foreach (var malformed in new[] { profile with { Binding = TestData.Binding }, profile with { ApiKey = null }, profile with { KeyFile = null },
                profile with { KeyFile = "relative.json" }, profile with { Kind = "human", Binding = TestData.Binding } })
            {
                var config = new ProfileConfig { Profiles = [malformed] };
                await File.WriteAllBytesAsync(Path.Combine(directory, "profiles.json"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(config, ProfileJson.Default.ProfileConfig));
                Assert.Equal("invalid_profile_config", (await Assert.ThrowsAsync<CliException>(() => profiles.ReadAsync(default))).Code);
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Configuration_reports_a_workspace_that_moved()
    {
        var directory = DirectoryPath(); var path = WriteKey(directory); var profiles = new ProfileStore(directory);
        try
        {
            var result = await ApiKeyConfiguration.RunAsync(new("api-key", path, TimeSpan.FromSeconds(30)), profiles, default,
                (_, _) => Task.FromResult(TestData.Connection with { Resource = "https://renamed.corfedo.example/api" }));
            Assert.True(result.WorkspaceMoved);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Configuration_rejects_binding_and_unbound_tokens_without_saving_a_profile()
    {
        var directory = DirectoryPath(); var path = WriteKey(directory); var profiles = new ProfileStore(directory);
        try
        {
            foreach (var info in new[] { TestData.Connection with { ClientId = "different" },
                TestData.Connection with { TenantId = Guid.NewGuid() }, TestData.Connection with { ActorId = Guid.NewGuid() },
                TestData.Connection with { ClientConnectionId = Guid.NewGuid() }, TestData.Connection with { Kind = "interactive" },
                TestData.Connection with { DpopBound = false } })
            {
                Assert.Equal("connection_mismatch", (await Assert.ThrowsAsync<CliException>(() => ApiKeyConfiguration.RunAsync(
                    new("key", path, TimeSpan.FromSeconds(30)), profiles, default, (_, _) => Task.FromResult(info)))).Code);
                Assert.Empty((await profiles.ReadAsync(default)).Profiles);
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Replaced_authentication_options_are_usage_errors()
    {
        foreach (var option in new[] { "--api", "--client-id", "--expected-tenant", "--key-ref", "--key-id", "--issuer", "--resource" })
            Assert.Equal(2, await CliApplication.RunAsync(["auth", "configure-api-key", "--key-file", "/key.json", option, "old"], Stream.Null, TextWriter.Null, TextWriter.Null));
        foreach (var option in new[] { "--issuer", "--resource" })
            Assert.Equal(2, await CliApplication.RunAsync(["auth", "login", "--api", "https://api.example/", option, "old"], Stream.Null, TextWriter.Null, TextWriter.Null));
    }
}
