using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Client;
using Corfedo.Cli.Output;
using Xunit;

namespace Corfedo.Cli.Tests;

public sealed class OfflineCommandTests
{
    [Fact]
    public async Task Version_identifies_the_build_the_linked_sdk_and_the_bundled_contract()
    {
        using var stdout = new MemoryStream();
        Assert.Equal(0, await OfflineCommands.VersionAsync(new(stdout), default));
        using var document = JsonDocument.Parse(stdout.ToArray());
        var data = document.RootElement.GetProperty("data");
        Assert.Equal(CliVersion.Current, data.GetProperty("cliVersion").GetString());
        Assert.Equal(RuntimeInformation.RuntimeIdentifier, data.GetProperty("platform").GetString());
        var sdk = typeof(CorfedoClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Equal(sdk.Split('+')[0], data.GetProperty("sdkVersion").GetString());
        using var contractLock = JsonDocument.Parse(await File.ReadAllBytesAsync(
            Path.Combine(AppContext.BaseDirectory, "contracts", "api-v1.lock.json")));
        Assert.Equal(contractLock.RootElement.GetProperty("sha256").GetString(), data.GetProperty("contractSha256").GetString());
    }

    [Fact]
    public async Task Capabilities_advertise_implemented_commands_and_distinguish_request_schemas()
    {
        using var stdout = new MemoryStream();
        Assert.Equal(0, await OfflineCommands.CapabilitiesAsync(new(stdout), default));
        using var document = JsonDocument.Parse(stdout.ToArray());
        var data = document.RootElement.GetProperty("data");
        Assert.Equal(CommandCatalog.Implemented, data.GetProperty("commands").EnumerateArray().Select(x => x.GetString()));
        Assert.True(data.GetProperty("remoteReadsAvailable").GetBoolean());
        Assert.False(data.GetProperty("remoteConnectionRevocationAvailable").GetBoolean());
        Assert.Contains("search", data.GetProperty("requestSchemas").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("text", data.GetProperty("defaultFormat").GetString());
    }

    [Fact]
    public async Task File_schema_retains_the_public_contract_and_addresses_by_path()
    {
        using var stdout = new MemoryStream();
        Assert.Equal(0, await OfflineCommands.SchemaAsync("read", new(stdout), default));
        using var document = JsonDocument.Parse(stdout.ToArray());
        var data = document.RootElement.GetProperty("data");
        var schema = data.GetProperty("schema");
        Assert.Equal("#/components/schemas/ReadCodeFile", schema.GetProperty("$ref").GetString());
        var models = schema.GetProperty("components").GetProperty("schemas");
        var properties = models.GetProperty("ReadCodeFile").GetProperty("properties").EnumerateObject().Select(property => property.Name).ToArray();
        Assert.Contains("repository", properties); Assert.Contains("path", properties); Assert.Contains("revision", properties); Assert.Contains("lines", properties);
        Assert.DoesNotContain("file", properties);
        Assert.True(models.TryGetProperty("CodeLineSelection", out _)); Assert.False(models.TryGetProperty("CodeFilePin", out _));
        Assert.True(data.GetProperty("commandImplemented").GetBoolean());
        Assert.Equal("platform-export", data.GetProperty("contractState").GetString());
    }

    [Fact]
    public async Task Unknown_schema_returns_usage_envelope_without_echoing_input()
    {
        using var stdout = new MemoryStream();
        Assert.Equal(2, await OfflineCommands.SchemaAsync("secret-looking-user-input", new(stdout), default));
        var text = Encoding.UTF8.GetString(stdout.ToArray());
        Assert.DoesNotContain("secret-looking-user-input", text);
        using var document = JsonDocument.Parse(text);
        Assert.Equal("error", document.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("invalid_command", document.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Output_limit_emits_one_failure_without_any_partial_success_bytes()
    {
        using var stdout = new MemoryStream();
        var output = new CliOutput(stdout, maximumBytes: 256);
        Assert.Equal(2, await output.WriteAsync("schema", json => json.WriteStringValue(new string('x', 1000)), default));
        using var document = JsonDocument.Parse(stdout.ToArray());
        Assert.Equal("error", document.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("output_limit_exceeded", document.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("schema", document.RootElement.GetProperty("command").GetString());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("data").ValueKind);
    }
}
