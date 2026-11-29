using System.CommandLine;
using System.Text.Json;
using Corfedo.Cli.Authentication;
using Corfedo.Cli.Output;

namespace Corfedo.Cli.Profiles;

internal static class ProfileCommands
{
    internal static void Register(RootCommand root, CliOutput output, ProfileStore profiles, Option<string?> selectedProfile)
    {
        var group = new Command("profile", "Manage non-secret connection aliases.");
        root.Subcommands.Add(group);
        var list = new Command("list", "List cached local profiles.");
        list.SetAction(async (_, ct) =>
        {
            var config = await profiles.ReadAsync(ct).ConfigureAwait(false);
            return await output.WriteAsync("profile list", json => JsonSerializer.Serialize(json, config, ProfileJson.Default.ProfileConfig), ct, text: writer =>
            {
                if (config.Profiles.Count == 0) writer.WriteLine("No profiles. Run corfedo auth --help to configure a connection.");
                foreach (var profile in config.Profiles) writer.WriteLine($"{TextPresentation.Safe(profile.Name)}\t{TextPresentation.Safe(profile.Kind)}\t{profile.Binding?.TenantId ?? profile.ApiKey!.TenantId}{(config.DefaultProfile == profile.Name ? " (default)" : "")}");
            }).ConfigureAwait(false);
        });
        group.Subcommands.Add(list);
        var show = new Command("show", "Show a cached local profile.");
        show.SetAction(async (parsed, ct) =>
        {
            var profile = await profiles.ResolveAsync(parsed.GetValue(selectedProfile), ct).ConfigureAwait(false);
            return await output.WriteAsync("profile show", json => JsonSerializer.Serialize(json, profile, ProfileJson.Default.CliProfile), ct, text: writer => TextPresentation.Profile(writer, profile)).ConfigureAwait(false);
        });
        group.Subcommands.Add(show);
        var use = new Command("use", "Select the default alias for subsequent invocations.");
        var name = new Argument<string>("name");
        use.Arguments.Add(name);
        use.SetAction(async (parsed, ct) =>
        {
            var selected = parsed.GetRequiredValue(name);
            ProfileStore.ValidateName(selected);
            await profiles.MutateAsync((config, _) =>
            {
                if (!config.Profiles.Any(profile => profile.Name == selected)) throw new CliException("profile_not_found", 2);
                config.DefaultProfile = selected;
                return Task.CompletedTask;
            }, ct).ConfigureAwait(false);
            return await output.WriteAsync("profile use", json => { json.WriteStartObject(); json.WriteString("defaultProfile", selected); json.WriteEndObject(); }, ct, text: writer => writer.WriteLine($"Default profile: {TextPresentation.Safe(selected)}")).ConfigureAwait(false);
        });
        group.Subcommands.Add(use);
        var remove = new Command("remove", "Forget local references without remote revocation.");
        var removeName = new Argument<string>("name");
        var localOnly = new Option<bool>("--local-only") { Required = true };
        var yes = new Option<bool>("--yes") { Required = true };
        remove.Arguments.Add(removeName); remove.Options.Add(localOnly); remove.Options.Add(yes);
        remove.SetAction(async (parsed, ct) =>
        {
            if (!parsed.GetValue(localOnly) || !parsed.GetValue(yes)) throw new CliException("confirmation_required", 2);
            var selected = parsed.GetRequiredValue(removeName);
            ProfileStore.ValidateName(selected);
            CliProfile? removed = null;
            HumanSession? session = null;
            using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await profiles.MutateAsync((config, _) =>
            {
                ct.ThrowIfCancellationRequested();
                removed = config.Profiles.SingleOrDefault(item => item.Name == selected) ?? throw new CliException("profile_not_found", 2);
                if (removed.Kind == "human" && !config.Profiles.Any(other => other.Name != selected && ProfileConnections.SameCredential(other, removed)))
                    session = HumanSession.For(profiles, removed.DpopKey!);
                config.Profiles.Remove(removed);
                if (config.DefaultProfile == selected) config.DefaultProfile = null;
                return Task.CompletedTask;
            }, settlement.Token, async (config, token) =>
            {
                if (session is not null && !config.Profiles.Any(profile => ProfileConnections.SameCredential(profile, removed!)))
                {
                    try { await session.ForgetAsync(removed!, token).ConfigureAwait(false); }
                    catch (Exception error) when (error is CliException or IOException or UnauthorizedAccessException or OperationCanceledException)
                    { throw new CliException("credential_cleanup_pending", 9); }
                }
            }).ConfigureAwait(false);
            return await output.WriteAsync("profile remove", json =>
            { json.WriteStartObject(); json.WriteString("profile", selected); json.WriteBoolean("localOnly", true); json.WriteBoolean("remoteRevocationAttempted", false); json.WriteEndObject(); }, ct, text: writer => writer.WriteLine($"Removed local profile {TextPresentation.Safe(selected)}. Remote access was not revoked.")).ConfigureAwait(false);
        });
        group.Subcommands.Add(remove);
    }

}
