using System.CommandLine;
using System.Text.Json;
using Corfedo.Client;
using Corfedo.Client.Authentication;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Authentication;

internal sealed record HumanLoginArguments(Uri Api, string? Profile, bool Replace, bool NonInteractive,
    string? ClientId, Guid? TenantId, TimeSpan Timeout);
// WorkspaceMoved: the workspace's issuer names another address than --api, which keeps working but should be replaced.
internal sealed record ProfileLoginResult(CliProfile Profile, bool CleanupPending, bool WorkspaceMoved);

internal static class HumanLogin
{
    /// <summary>Corfedo CLI's Client ID Metadata Document URL.</summary>
    internal const string DefaultClientId = "https://clients.corfedo.ai/cli.json";
    /// <summary>Every capability the CLI's commands use. The consent page lists each as a checked box the person can clear, and the
    /// connection holds only the checked ones.</summary>
    internal static readonly string[] Scopes =
    [
        "corfedo:repositories:code:read", "corfedo:repositories:dependencies:read", "corfedo:repositories:security:read", "corfedo:ai:invoke",
        "corfedo:tenant:contexts:read", "corfedo:tenant:contexts:write", "corfedo:tenant:workspace-contexts:write", "offline_access"
    ];

    internal static void Register(Command auth, CliOutput output, ProfileStore profiles,
        Option<string?> profile, Option<bool> nonInteractive, Option<int> timeout, BrowserPrompt prompt)
    {
        var command = new Command("login", "Discover authentication from the API, open the browser and save the verified connection.");
        var api = new Option<Uri>("--api")
        {
            Required = true, Description = "Corfedo HTTPS workspace URL, for example https://acme.corfedo.app/.",
            CustomParser = result =>
            {
                if (result.Tokens.Count == 1 && Uri.TryCreate(result.Tokens[0].Value, UriKind.Absolute, out var value)
                    && value.Scheme == Uri.UriSchemeHttps) return value;
                result.AddError("--api requires an absolute HTTPS URL.");
                return null!;
            }
        };
        var replace = new Option<bool>("--replace") { Description = "Reauthenticate an explicitly selected existing human profile." };
        var clientId = new Option<string?>("--client-id") { Description = "Client ID override; the Corfedo CLI metadata document by default." };
        var tenant = new Option<Guid?>("--expected-tenant") { Description = "Optional workspace constraint; otherwise selected in the browser." };
        command.Options.Add(api); command.Options.Add(replace); command.Options.Add(clientId); command.Options.Add(tenant);
        command.SetAction(async (parsed, ct) =>
        {
            var result = await RunAsync(new(parsed.GetRequiredValue(api), parsed.GetValue(profile), parsed.GetValue(replace),
                parsed.GetValue(nonInteractive), parsed.GetValue(clientId),
                parsed.GetValue(tenant), TimeSpan.FromSeconds(parsed.GetValue(timeout))),
                profiles, ct, prompt: prompt).ConfigureAwait(false);
            return await output.WriteAsync("auth login", json => JsonSerializer.Serialize(json, result.Profile, ProfileJson.Default.CliProfile), ct,
                warnings: [.. result.CleanupPending ? ["credential_cleanup_pending"] : Array.Empty<string>(),
                    .. result.WorkspaceMoved ? ["workspace_moved"] : Array.Empty<string>()],
                text: writer =>
                {
                    TextPresentation.Profile(writer, result.Profile);
                    writer.WriteLine($"Stored in: {CredentialStores.Describe(result.Profile.DpopKey!)}");
                }).ConfigureAwait(false);
        });
        auth.Subcommands.Add(command);
    }

    internal static async Task<ProfileLoginResult> RunAsync(HumanLoginArguments args, ProfileStore profiles, CancellationToken ct,
        HumanSession? session = null, Func<HumanAuthenticationOptions, CorfedoClientOptions, CancellationToken, Task<CorfedoCredentials>>? signIn = null,
        Func<string, StoredDpopKey>? createProofKey = null, Action<DpopKeyReference>? deleteProofKey = null, BrowserPrompt? prompt = null)
    {
        if (args.NonInteractive) throw new CliException("interaction_required", 3);
        var name = args.Profile ?? "default";
        ProfileStore.ValidateName(name);
        if (args.Replace && args.Profile is null) throw new CliException("profile_required", 2);
        var existing = (await profiles.ReadAsync(ct).ConfigureAwait(false)).Profiles.SingleOrDefault(profile => profile.Name == name);
        if (args.Replace && existing is null) throw new CliException("profile_not_found", 2);
        if (existing is not null && (!args.Replace || existing.Kind != "human")) throw new CliException("profile_exists", 2);
        if (existing is not null && args.Api != existing.Binding!.ApiBaseUri) throw new CliException("connection_mismatch", 3);
        var tag = DpopKeyReference.NewTag(args.Api, name);
        using var storedKey = createProofKey is null ? CredentialStores.CreateProofKey(profiles, tag) : createProofKey(tag);
        session ??= HumanSession.For(profiles, storedKey.Reference);
        using var prompting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var published = false;
        try
        {
            var options = new HumanAuthenticationOptions
            {
                ProofKey = storedKey.Key, ApiBaseUri = args.Api, ClientId = args.ClientId ?? DefaultClientId,
                TenantId = args.TenantId ?? existing?.Binding?.TenantId, ActorId = existing?.Binding?.ActorId,
                OpenBrowser = BrowserPrompt.CanOpenBrowser, Scopes = Scopes,
                BrowserSignInStarted = prompt is null ? null : signIn => prompt.Started(signIn, prompting.Token)
            };
            CorfedoCredentials credentials;
            try
            {
                credentials = await (signIn ?? CorfedoAuthentication.SignInAsync)(options,
                    new() { RequestTimeout = args.Timeout }, ct).ConfigureAwait(false);
            }
            finally { await prompting.CancelAsync().ConfigureAwait(false); }
            if (!ReferenceEquals(credentials.ProofKey, storedKey.Key)) throw new CliException("connection_mismatch", 3);
            if (existing is not null && (credentials.Binding.TenantId != existing.Binding!.TenantId
                || credentials.Binding.ActorId != existing.Binding!.ActorId || credentials.Binding.Issuer != existing.Binding!.Issuer
                || credentials.Binding.Resource != existing.Binding!.Resource))
                throw new CliException("connection_mismatch", 3);
            var created = new CliProfile { Name = name, Kind = "human", ApiBaseUri = credentials.Binding.ApiBaseUri, Binding = credentials.Binding, DpopKey = storedKey.Reference };
            using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var cleanup = await ProfileConnections.SaveAsync(profiles, created, credentials, session, settlement.Token,
                args.Replace ? existing : null).ConfigureAwait(false);
            published = true;
            ct.ThrowIfCancellationRequested();
            return new(created, cleanup, credentials.Binding.Issuer != args.Api.AbsoluteUri);
        }
        catch (Exception original)
        {
            if (!published)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    await profiles.WithLockAsync((config, _) =>
                    {
                        if (!config.Profiles.Any(profile => profile.DpopKey == storedKey.Reference))
                            (deleteProofKey ?? (reference => CredentialStores.DeleteProofKey(profiles, reference)))(storedKey.Reference);
                        return Task.CompletedTask;
                    }, cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is CliException or IOException or UnauthorizedAccessException or OperationCanceledException)
                { original.Data["corfedoCleanupPending"] = true; }
            }
            throw;
        }
    }
}
