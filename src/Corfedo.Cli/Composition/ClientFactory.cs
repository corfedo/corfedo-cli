using Corfedo.Client;
using Corfedo.Client.Authentication;
using Corfedo.Client.Models;
using Corfedo.Cli.Authentication;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Composition;

internal static class ClientFactory
{
    internal static async Task<CommandClient> OpenAsync(CliProfile profile, ProfileStore profiles, CorfedoClientOptions options, CancellationToken ct,
        Func<CorfedoClient, CancellationToken, Task<ConnectionInfo>>? inspect = null)
    {
        if (profile.Kind == "human")
            return await HumanSession.For(profiles, profile.DpopKey!).OpenAsync(profile, options, ct, inspect).ConfigureAwait(false);
        var key = await ReadKeyAsync(profile.KeyFile!, ct).ConfigureAwait(false);
        var client = new CorfedoClient(profile.ApiBaseUri, key, options);
        try
        {
            var info = await (inspect is null ? client.Connection.GetAsync(ct) : inspect(client, ct)).ConfigureAwait(false);
            if (!profile.ApiKey!.Matches(info)) throw new CliException("connection_mismatch", 3);
            return new(client);
        }
        catch { client.Dispose(); throw; }
    }

    internal static async Task<CorfedoApiKey> ReadKeyAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var file = new FileInfo(path);
            if (!Path.IsPathFullyQualified(path) || file.LinkTarget is not null || !file.Exists || file.Length > 64 * 1024)
                throw new CliException("key_store_unavailable", 9);
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite
                | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                throw new CliException("key_store_unavailable", 9);
            return await CorfedoApiKey.FromFileAsync(path, ct).ConfigureAwait(false);
        }
        catch (ArgumentException) { throw new CliException("invalid_api_key", 2); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new CliException("key_store_unavailable", 9); }
    }
}

internal sealed class CommandClient(CorfedoClient client, CorfedoProofKey? proofKey = null) : IAsyncDisposable
{
    internal CorfedoClient Client { get; } = client;
    public ValueTask DisposeAsync() { Client.Dispose(); proofKey?.Dispose(); return ValueTask.CompletedTask; }
}
