namespace Corfedo.Cli;

internal sealed class CliException(string code, int exitCode) : Exception(code)
{
    internal string Code { get; } = code;
    internal int ExitCode { get; } = exitCode;
}
