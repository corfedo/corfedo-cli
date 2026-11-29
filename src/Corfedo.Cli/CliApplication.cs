using System.CommandLine;
using System.CommandLine.Help;
using System.Text.Json;
using Corfedo.Client;
using Corfedo.Cli.Ai;
using Corfedo.Cli.Authentication;
using Corfedo.Cli.Commands;
using Corfedo.Cli.Contexts;
using Corfedo.Cli.Dependencies;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli;

internal static class CliApplication
{
    internal static async Task<int> RunAsync(string[] args, Stream stdout, TextWriter help,
        TextWriter stderr, CancellationToken cancellationToken = default, ProfileStore? profiles = null, Stream? stdin = null,
        CliTerminal? terminal = null, AiOpener? ai = null, ContextOpener? contexts = null, DependencyOpener? dependencies = null)
    {
        var output = new CliOutput(stdout, errorOutput: stderr) { Text = true };
        using var deadline = new CancellationTokenSource();
        var root = new RootCommand("Corfedo public API client");
        root.Directives.Clear();
        foreach (var option in root.Options.OfType<VersionOption>().ToArray()) root.Options.Remove(option);

        var version = new Command("version", "Show the CLI version, commit, platform, SDK version and API contract.");
        version.SetAction((_, ct) => OfflineCommands.VersionAsync(output, ct));
        root.Subcommands.Add(version);
        var update = new Command("update", "Check for or install the latest Corfedo CLI release.");
        var checkUpdate = new Option<bool>("--check");
        update.Options.Add(checkUpdate);
        update.SetAction((parsed, ct) => CliUpdater.RunAsync(output, parsed.GetValue(checkUpdate), ct));
        root.Subcommands.Add(update);
        var capabilities = new Command("capabilities", "Show implemented commands and supported request schemas.");
        capabilities.SetAction((_, ct) => OfflineCommands.CapabilitiesAsync(output, ct));
        root.Subcommands.Add(capabilities);
        var schema = new Command("schema", "Show a public request schema from the bundled contract.");
        var selectedCommand = new Option<string>("--command") { Required = true };
        schema.Options.Add(selectedCommand);
        schema.SetAction((parsed, ct) => OfflineCommands.SchemaAsync(parsed.GetRequiredValue(selectedCommand), output, ct));
        root.Subcommands.Add(schema);

        var format = new Option<string>("--format") { Recursive = true, DefaultValueFactory = _ => "text", Description = "Output format: text (human-readable), json (one envelope), jsonl (page stream)." };
        format.AcceptOnlyFromAmong("text", "json", "jsonl");
        root.Options.Add(format);
        var nonInteractive = new Option<bool>("--non-interactive") { Recursive = true };
        root.Options.Add(nonInteractive);
        var selectedProfile = new Option<string?>("--profile") { Recursive = true };
        var timeout = new Option<int>("--timeout") { Recursive = true, DefaultValueFactory = _ => 30 };
        var allowPartial = new Option<bool>("--allow-partial") { Recursive = true };
        root.Options.Add(selectedProfile); root.Options.Add(timeout); root.Options.Add(allowPartial);
        var configuration = profiles ?? ProfileStore.UserDefault();
        ProfileCommands.Register(root, output, configuration, selectedProfile);
        var input = stdin ?? Console.OpenStandardInput();
        AuthCommands.Register(root, output, configuration, selectedProfile, nonInteractive, timeout, new BrowserPrompt(stderr, input));
        var maximumOutput = new Option<int>("--max-output-bytes") { Recursive = true, DefaultValueFactory = _ => 8 * 1024 * 1024 };
        root.Options.Add(maximumOutput);
        ReadCommands.Register(root, output, configuration, selectedProfile, timeout, allowPartial, format, input, cancellationToken, deadline.Token);
        ai ??= (profile, options, ct) => AiSession.OpenAsync(profile, configuration, options, ct);
        AskCommand.Register(root, output, configuration, selectedProfile, timeout, allowPartial, format, stderr, terminal ?? CliTerminal.None, ai);
        ConversationCommands.Register(root, output, configuration, selectedProfile, timeout, ai);
        contexts ??= (profile, options, ct) => ContextSession.OpenAsync(profile, configuration, options, ct);
        ContextCommands.Register(root, output, configuration, selectedProfile, timeout, contexts);
        dependencies ??= (profile, options, ct) => DependencySession.OpenAsync(profile, configuration, options, ct);
        DependencyCommands.Register(root, output, configuration, selectedProfile, timeout, allowPartial, format, input, cancellationToken, deadline.Token,
            dependencies);
        var parsed = root.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
        var invocation = new InvocationConfiguration
        {
            EnableDefaultExceptionHandler = false, Output = help, Error = TextWriter.Null,
            // Credential and profile settlement must finish after a process cancellation.
            ProcessTerminationTimeout = TimeSpan.FromSeconds(65)
        };
        try
        {
            if (parsed.Action is HelpAction) return await parsed.InvokeAsync(invocation, cancellationToken).ConfigureAwait(false);
            if (parsed.Errors.Count != 0 || parsed.CommandResult.Command.Action is null)
            {
                await stderr.WriteLineAsync(parsed.UnmatchedTokens.Count != 0
                    ? "Unknown command or option. See usage below."
                    : parsed.CommandResult.Command.Action is null
                    ? $"{parsed.CommandResult.Command.Name} requires a subcommand."
                    : "Invalid command or arguments. See usage below.").ConfigureAwait(false);
                var helpArguments = CommandPath(parsed.CommandResult.Command).Append("--help").ToArray();
                await root.Parse(helpArguments).InvokeAsync(new InvocationConfiguration { Output = stderr, Error = TextWriter.Null }, cancellationToken).ConfigureAwait(false);
                return 2;
            }
            output.Text = parsed.GetValue(format) == "text";
            if (parsed.GetValue(timeout) is < 1 or > 300)
                return await output.WriteAsync("corfedo", null, cancellationToken, "invalid_timeout", 2).ConfigureAwait(false);
            if (parsed.GetValue(maximumOutput) is < 4096 or > 64 * 1024 * 1024)
                return await output.WriteAsync("corfedo", null, cancellationToken, "invalid_output_limit", 2).ConfigureAwait(false);
            output.SetMaximumBytes(parsed.GetValue(maximumOutput));
            // ask is bounded by its stream's idle timeout or, without streaming, by the credential's lifetime; --timeout bounds its requests.
            if (parsed.CommandResult.Command.Name != "ask")
                deadline.CancelAfter(parsed.CommandResult.Command.Name == "login" && parsed.GetResult(timeout) is not { Implicit: false }
                    ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(parsed.GetValue(timeout)));
            using var invocationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try { return await parsed.InvokeAsync(invocation, invocationCancellation.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
            { return output.DeliveryStarted ? 6 : await output.WriteAsync("corfedo", null, CancellationToken.None, "deadline_exceeded", 6).ConfigureAwait(false); }
        }
        catch (OperationCanceledException)
        { return output.DeliveryStarted ? 130 : await output.WriteAsync("corfedo", null, CancellationToken.None, "cancelled", 130).ConfigureAwait(false); }
        catch (CorfedoClientException error)
        {
            var failure = ResultPolicy.Failure(error);
            return output.DeliveryStarted ? failure.Exit : await output.WriteAsync("corfedo", null, CancellationToken.None,
                failure.Code, failure.Exit, sdkError: error).ConfigureAwait(false);
        }
        catch (CliException error)
        { await CleanupWarningAsync(error, stderr).ConfigureAwait(false); return output.DeliveryStarted ? error.ExitCode : await output.WriteAsync("corfedo", null, CancellationToken.None, error.Code, error.ExitCode).ConfigureAwait(false); }
        catch (JsonException)
        { return await output.WriteAsync("corfedo", null, CancellationToken.None, "invalid_request", 2).ConfigureAwait(false); }
        catch (ArgumentException)
        { return await output.WriteAsync("corfedo", null, CancellationToken.None, "invalid_request", 2).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { await CleanupWarningAsync(error, stderr).ConfigureAwait(false); return output.DeliveryStarted ? 9 : await output.WriteAsync("corfedo", null, CancellationToken.None, "local_io_error", 9).ConfigureAwait(false); }
        catch (Exception error)
        { await CleanupWarningAsync(error, stderr).ConfigureAwait(false); return output.DeliveryStarted ? 1 : await output.WriteAsync("corfedo", null, CancellationToken.None, "internal_error", 1).ConfigureAwait(false); }
    }
    private static Task CleanupWarningAsync(Exception error, TextWriter stderr) => error.Data["corfedoCleanupPending"] is true
        ? stderr.WriteLineAsync("Warning: credential cleanup could not be confirmed; the original operation failed.")
        : Task.CompletedTask;

    private static IEnumerable<string> CommandPath(Command command)
    {
        var names = new Stack<string>();
        while (command is not RootCommand)
        {
            names.Push(command.Name);
            command = command.Parents.OfType<Command>().First();
        }
        return names;
    }
}
