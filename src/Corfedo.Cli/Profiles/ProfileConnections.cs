using Corfedo.Client.Authentication;
using Corfedo.Cli.Authentication;

namespace Corfedo.Cli.Profiles;

internal static class ProfileConnections
{
    internal static bool SameCredential(CliProfile left, CliProfile right) => left.Kind == "human" && right.Kind == "human" && left.Binding!.Issuer == right.Binding!.Issuer
        && left.Binding!.Resource == right.Binding!.Resource && left.Binding!.ClientId == right.Binding!.ClientId
        && left.Binding!.ClientConnectionId == right.Binding!.ClientConnectionId;

    // Returns whether old-credential cleanup needs attention; committed metadata and new credentials remain usable.
    internal static async Task<bool> SaveAsync(ProfileStore profiles, CliProfile created,
        CorfedoCredentials? credentials, HumanSession? session, CancellationToken ct, CliProfile? replaced = null)
    {
        if (credentials is not null && credentials.Binding != created.Binding) throw new CliException("connection_mismatch", 3);
        var saved = false;
        var committed = false;
        var cleanupPending = false;
        try
        {
            await profiles.MutateAsync(async (config, token) =>
            {
                var current = config.Profiles.SingleOrDefault(profile => profile.Name == created.Name);
                if (replaced is null && current is not null) throw new CliException("profile_exists", 2);
                if (replaced is not null && current != replaced) throw new CliException("profile_changed", 2);
                if (credentials is not null)
                {
                    if (replaced is not null && SameCredential(replaced, created)) throw new CliException("connection_mismatch", 3);
                    await session!.SaveAsync(credentials, token).ConfigureAwait(false);
                    saved = true;
                }
                if (current is not null) config.Profiles.Remove(current);
                config.Profiles.Add(created);
                config.DefaultProfile ??= created.Name;
            }, ct, async (config, token) =>
            {
                committed = true;
                if (replaced?.Kind == "human" && !config.Profiles.Any(profile => SameCredential(profile, replaced)))
                {
                    try
                    {
                        // A replacement may keep its credentials in another store than the profile it replaces.
                        var forget = CredentialStores.SameStore(replaced.DpopKey!, created.DpopKey!) ? session! : HumanSession.For(profiles, replaced.DpopKey!);
                        await forget.ForgetAsync(replaced, token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is CliException or IOException or UnauthorizedAccessException or OperationCanceledException)
                    { cleanupPending = true; }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception original)
        {
            if (saved && !committed)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    // Recheck references under the profile lock before deleting a credential.
                    await profiles.WithLockAsync(async (config, token) =>
                    {
                        if (!config.Profiles.Any(profile => SameCredential(profile, created)))
                            await session!.ForgetAsync(created, token).ConfigureAwait(false);
                    }, cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is CliException or IOException or UnauthorizedAccessException or OperationCanceledException)
                { original.Data["corfedoCleanupPending"] = true; }
            }
            throw;
        }
        return cleanupPending;
    }

    internal static async Task<CliProfile> LogoutAsync(ProfileStore profiles, string? name, CancellationToken ct,
        HumanSession? session = null)
    {
        CliProfile? selected = null;
        await profiles.WithLockAsync(async (config, token) =>
        {
            var alias = name ?? config.DefaultProfile ?? throw new CliException("profile_required", 2);
            selected = config.Profiles.SingleOrDefault(profile => profile.Name == alias) ?? throw new CliException("profile_not_found", 2);
            if (selected.Kind != "human") throw new CliException("api_key_logout_unsupported", 2);
            await (session ?? HumanSession.For(profiles, selected.DpopKey!)).ForgetAsync(selected, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return selected!;
    }
}
