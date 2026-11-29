using System.Diagnostics;

namespace Corfedo.Cli;

internal static class OutputStreams
{
    internal static async Task CheckAsync(string executable)
    {
        foreach (var args in new[]
        {
            new[] { "auth", "--format", "json" }, new[] { "profile", "use" },
            new[] { "unknown-command" }, new[] { "version", "--token", "secret-looking-argument" },
            new[] { "version", "--format", "invalid" }
        })
        {
            var (exit, stdout, stderr) = await RunAsync(executable, args);
            if (exit != 2 || stdout.Length != 0 || !stderr.Contains("corfedo", StringComparison.Ordinal)
                || stderr.Contains("secret-looking-argument", StringComparison.Ordinal))
                throw new Exception("Automatic usage must be sanitized and confined to stderr.");
        }
        var help = await RunAsync(executable, ["auth", "login", "--help"]);
        if (help.Exit != 0 || help.Stderr.Length != 0 || !help.Stdout.Contains("--api", StringComparison.Ordinal)
            || (help.Stdout.Contains("--issuer", StringComparison.Ordinal) || help.Stdout.Contains("--resource", StringComparison.Ordinal)))
            throw new Exception("Explicit help stream or API-only login options failed.");
        var noninteractive = await RunAsync(executable, ["auth", "login", "--api", "https://api.example/", "--non-interactive"]);
        if (noninteractive.Exit != 3 || noninteractive.Stdout.Length != 0 || !noninteractive.Stderr.Contains("interaction", StringComparison.Ordinal))
            throw new Exception("Text operational errors must use stderr.");
        Console.WriteLine("Native output streams passed: usage/errors on stderr, explicit help on stdout and API-only login parsing.");
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string executable, string[] args)
    {
        var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new Exception("CLI did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await stdout, await stderr);
    }
}
