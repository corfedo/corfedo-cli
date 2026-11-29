using System.CommandLine;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Authentication;

internal static class AuthCommands
{
    internal static void Register(RootCommand root, CliOutput output, ProfileStore profiles, Option<string?> selectedProfile,
        Option<bool> nonInteractive, Option<int> timeout, BrowserPrompt prompt)
    {
        var auth = new Command("auth", "Acquire credentials or inspect cached local authentication state.");
        root.Subcommands.Add(auth);
        HumanLogin.Register(auth, output, profiles, selectedProfile, nonInteractive, timeout, prompt);
        ApiKeyConfiguration.Register(auth, output, profiles, selectedProfile, timeout);
        var logout = new Command("logout", "Delete cached human credentials locally, retaining the profile for re-login. Remote access is not revoked.");
        logout.SetAction(async (parsed, ct) =>
        {
            var profile = await ProfileConnections.LogoutAsync(profiles, parsed.GetValue(selectedProfile), ct).ConfigureAwait(false);
            return await output.WriteAsync("auth logout", json =>
            {
                json.WriteStartObject(); json.WriteString("profile", profile.Name);
                json.WriteBoolean("localCredentialsDeleted", true); json.WriteBoolean("remoteRevocationAttempted", false); json.WriteEndObject();
            }, ct, text: writer => writer.WriteLine($"Logged out locally: {TextPresentation.Safe(profile.Name)}. Profile retained; remote access was not revoked.")).ConfigureAwait(false);
        });
        auth.Subcommands.Add(logout);
        var status = new Command("status", "Inspect cached local credential state without contacting the server.");
        status.SetAction(async (parsed, ct) =>
        {
            var profile = await profiles.ResolveAsync(parsed.GetValue(selectedProfile), ct).ConfigureAwait(false);
            var record = profile.Kind == "human" ? await HumanSession.For(profiles, profile.DpopKey!).StatusAsync(profile.Binding!, ct).ConfigureAwait(false) : null;
            return await output.WriteAsync("auth status", json =>
            {
                json.WriteStartObject(); json.WriteString("profile", profile.Name); json.WriteBoolean("cached", true);
                json.WriteBoolean("serverAcceptanceChecked", false);
                json.WriteString("state", profile.Kind == "api-key" ? "apiKeyConfigured" : record?.State.ToString() ?? "missing");
                if (record is not null) json.WriteString("expiresAt", record.ExpiresAt);
                if (profile.DpopKey is not null)
                {
                    json.WriteString("proofKeyKind", profile.DpopKey.Kind);
                    json.WriteString("credentialStore", CredentialStores.Store(profile.DpopKey));
                }
                json.WriteEndObject();
            }, ct, text: writer =>
            {
                writer.WriteLine($"{TextPresentation.Safe(profile.Name)}: {(profile.Kind == "api-key" ? "API key configured" : record?.State.ToString() ?? "missing credentials")}");
                if (record is not null) writer.WriteLine($"Expires: {record.ExpiresAt:O}");
                if (profile.DpopKey is not null)
                {
                    writer.WriteLine($"Proof key: {profile.DpopKey.Kind}");
                    writer.WriteLine($"Stored in: {CredentialStores.Describe(profile.DpopKey)}");
                }
                writer.WriteLine("Cached local state; server acceptance has not been checked.");
            }).ConfigureAwait(false);
        });
        auth.Subcommands.Add(status);
        var disconnect = new Command("disconnect", "Report unsupported remote connection revocation.");
        var yes = new Option<bool>("--yes") { Required = true };
        disconnect.Options.Add(yes);
        disconnect.SetAction(async (parsed, ct) =>
        {
            if (!parsed.GetValue(yes)) throw new CliException("confirmation_required", 2);
            await profiles.ResolveAsync(parsed.GetValue(selectedProfile), ct).ConfigureAwait(false);
            return await output.WriteAsync("auth disconnect", json =>
            { json.WriteStartObject(); json.WriteBoolean("remoteRevocationConfirmed", false); json.WriteBoolean("localCredentialsDeleted", false); json.WriteEndObject(); },
                ct, "remote_revocation_unconfirmed", 10).ConfigureAwait(false);
        });
        auth.Subcommands.Add(disconnect);
    }

}
