using System.CommandLine;
using Corfedo.Client.Models;
using System.Text.Json;
using Corfedo.Client;
using Corfedo.Client.Authentication;
using Corfedo.Cli.Composition;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Authentication;

internal sealed record ApiKeyConfigurationArguments(string? Profile, string KeyFile, TimeSpan Timeout);
// WorkspaceMoved: the connection's resource is on another address than the key file's, which keeps working but should be replaced.
internal sealed record ApiKeyConfigurationResult(CliProfile Profile, bool WorkspaceMoved);

internal static class ApiKeyConfiguration
{
    internal static void Register(Command auth, CliOutput output, ProfileStore profiles,
        Option<string?> profile, Option<int> timeout)
    {
        var command = new Command("configure-api-key", "Discover API authentication and verify a consumer-provided API-key file.");
        var keyFile = new Option<string>("--key-file") { Required = true, Description = "Absolute path to a Corfedo API-key JSON file." };
        command.Options.Add(keyFile);
        command.SetAction(async (parsed, ct) =>
        {
            var result = await RunAsync(new(parsed.GetValue(profile),
                parsed.GetRequiredValue(keyFile), TimeSpan.FromSeconds(parsed.GetValue(timeout))), profiles, ct).ConfigureAwait(false);
            return await output.WriteAsync("auth configure-api-key", json => JsonSerializer.Serialize(json, result.Profile, ProfileJson.Default.CliProfile), ct,
                warnings: result.WorkspaceMoved ? ["workspace_moved"] : null,
                text: writer => TextPresentation.Profile(writer, result.Profile)).ConfigureAwait(false);
        });
        auth.Subcommands.Add(command);
    }

    internal static async Task<ApiKeyConfigurationResult> RunAsync(ApiKeyConfigurationArguments args, ProfileStore profiles, CancellationToken ct,
        Func<CorfedoClient, CancellationToken, Task<ConnectionInfo>>? inspect = null)
    {
        var name = args.Profile ?? "default";
        ProfileStore.ValidateName(name);
        if ((await profiles.ReadAsync(ct).ConfigureAwait(false)).Profiles.Any(profile => profile.Name == name))
            throw new CliException("profile_exists", 2);
        var key = await ClientFactory.ReadKeyAsync(args.KeyFile, ct).ConfigureAwait(false);
        using var connected = new CorfedoClient(key.ApiBaseUri, key, new() { RequestTimeout = args.Timeout });
        var info = await (inspect is null ? connected.Connection.GetAsync(ct) : inspect(connected, ct)).ConfigureAwait(false);
        if (info.Kind != "apiKey" || !info.DpopBound || info.ClientId != key.ClientId
            || info.ClientConnectionId != key.ClientConnectionId || info.TenantId != key.TenantId || info.ActorId != key.ActorId)
            throw new CliException("connection_mismatch", 3);
        var created = new CliProfile { Name = name, Kind = "api-key", ApiBaseUri = key.ApiBaseUri,
            KeyFile = args.KeyFile, ApiKey = ApiKeyIdentity.From(info) };
        using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ProfileConnections.SaveAsync(profiles, created, null, null, settlement.Token).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new(created, info.Resource != new Uri(key.ApiBaseUri, "api").AbsoluteUri);
    }
}
