using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Client;
using Corfedo.Cli.Authentication;
using Corfedo.Cli.Output;

namespace Corfedo.Cli;

internal static class OfflineCommands
{
    internal static Task<int> VersionAsync(CliOutput output, CancellationToken ct)
    {
        var cli = InformationalVersion(typeof(OfflineCommands).Assembly);
        var sdk = InformationalVersion(typeof(CorfedoClient).Assembly);
        var commit = cli.Split('+') is [_, var revision] ? revision : null;
        var platform = RuntimeInformation.RuntimeIdentifier;
        return output.WriteAsync("version", json =>
        {
            using var stream = Resource("api-v1.json");
            json.WriteStartObject();
            json.WriteString("cliVersion", CliVersion.Current);
            if (commit is not null) json.WriteString("commit", commit);
            json.WriteString("platform", platform);
            json.WriteString("sdkVersion", sdk.Split('+')[0]);
            json.WriteString("contractSha256", Convert.ToHexStringLower(SHA256.HashData(stream)));
            json.WriteEndObject();
        }, ct, text: writer => writer.WriteLine(commit is null
            ? $"corfedo {CliVersion.Current} ({platform})"
            : $"corfedo {CliVersion.Current} ({commit[..Math.Min(12, commit.Length)]}, {platform})"));
    }

    internal static Task<int> CapabilitiesAsync(CliOutput output, CancellationToken ct) => output.WriteAsync("capabilities", json =>
    {
        json.WriteStartObject();
        json.WriteStartArray("commands");
        foreach (var command in CommandCatalog.Implemented) json.WriteStringValue(command);
        json.WriteEndArray();
        json.WriteStartArray("requestSchemas");
        foreach (var command in CommandCatalog.RequestModels.Keys) json.WriteStringValue(command);
        json.WriteEndArray();
        json.WriteStartArray("formats");
        json.WriteStringValue("text");
        json.WriteStringValue("json");
        json.WriteStringValue("jsonl");
        json.WriteEndArray();
        json.WriteString("defaultFormat", "text");
        json.WriteBoolean("authenticationAvailable", true);
        json.WriteBoolean("humanPersistenceAvailable", CredentialStores.Available);
        json.WriteBoolean("remoteReadsAvailable", true);
        json.WriteBoolean("remoteConnectionRevocationAvailable", false);
        json.WriteBoolean("allPagesAvailable", true);
        json.WriteEndObject();
    }, ct, text: writer =>
    {
        writer.WriteLine("Formats: text (default), json, jsonl");
        writer.WriteLine("Commands:");
        foreach (var command in CommandCatalog.Implemented) writer.WriteLine("  " + command);
        writer.WriteLine("Human credential storage: " + (CredentialStores.Available ? "available" : "unavailable"));
        writer.WriteLine("Remote connection revocation: unavailable");
    });

    internal static Task<int> SchemaAsync(string command, CliOutput output, CancellationToken ct)
    {
        if (!CommandCatalog.RequestModels.TryGetValue(command, out var model))
            return output.WriteAsync("schema", null, ct, "invalid_command", 2);
        return output.WriteAsync("schema", json =>
        {
            using var stream = Resource("api-v1.json");
            using var contract = JsonDocument.Parse(stream);
            stream.Position = 0;
            var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
            json.WriteStartObject();
            json.WriteString("command", command);
            json.WriteBoolean("commandImplemented", CommandCatalog.Implemented.Contains(command));
            json.WriteString("contractState", "platform-export");
            json.WriteString("contractSha256", hash);
            json.WriteStartObject("schema");
            json.WriteString("$schema", "https://json-schema.org/draft/2020-12/schema");
            json.WriteString("$ref", "#/components/schemas/" + model);
            json.WritePropertyName("components");
            contract.RootElement.GetProperty("components").WriteTo(json);
            json.WriteEndObject();
            json.WriteEndObject();
        }, ct, text: writer =>
        {
            using var stream = Resource("api-v1.json");
            using var contract = JsonDocument.Parse(stream);
            var definition = contract.RootElement.GetProperty("components").GetProperty("schemas").GetProperty(model);
            writer.WriteLine($"Request schema for {command}: {model}");
            foreach (var property in definition.GetProperty("properties").EnumerateObject()) writer.WriteLine("  " + property.Name);
            writer.WriteLine("Use --format json for the complete machine-readable schema, including constraints and referenced types.");
        });
    }

    private static string InformationalVersion(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    private static Stream Resource(string name) => typeof(OfflineCommands).Assembly.GetManifestResourceStream("Corfedo.Cli." + name)
        ?? throw new InvalidOperationException("Required build input is missing.");
}
