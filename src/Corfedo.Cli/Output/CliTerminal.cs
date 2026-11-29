namespace Corfedo.Cli.Output;

/// <summary>Whether standard output and standard error are terminals, and the terminal's size in character cells.</summary>
internal sealed record CliTerminal(bool Output, bool Error, int Width = 80, int Height = 24)
{
    internal static readonly CliTerminal None = new(false, false);

    internal static CliTerminal Detect()
    {
        var output = !Console.IsOutputRedirected;
        var error = !Console.IsErrorRedirected;
        if (!output && !error) return None;
        try { return new(output, error, Math.Max(20, Console.WindowWidth), Math.Max(5, Console.WindowHeight)); }
        catch (Exception failure) when (failure is IOException or PlatformNotSupportedException) { return new(output, error); }
    }
}
