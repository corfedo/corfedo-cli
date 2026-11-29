using System.Reflection;
using System.Text.RegularExpressions;

namespace Corfedo.Cli;

internal static partial class CliVersion
{
    internal static string Current => typeof(CliVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
        .InformationalVersion.Split('+')[0];

    // Release precedence ignores build metadata and compares prerelease numbers numerically.
    internal static int Compare(string left, string right)
    {
        var a = Parse(left); var b = Parse(right);
        for (var index = 1; index <= 3; index++)
        {
            var result = Number(a.Groups[index].Value, b.Groups[index].Value);
            if (result != 0) return result;
        }
        var ap = a.Groups[4].Value; var bp = b.Groups[4].Value;
        if (ap.Length == 0 || bp.Length == 0) return ap.Length == bp.Length ? 0 : ap.Length == 0 ? 1 : -1;
        var ai = ap.Split('.'); var bi = bp.Split('.');
        for (var index = 0; index < Math.Min(ai.Length, bi.Length); index++)
        {
            var an = ai[index].All(char.IsAsciiDigit); var bn = bi[index].All(char.IsAsciiDigit);
            var result = an && bn ? Number(ai[index], bi[index]) : an != bn ? an ? -1 : 1
                : string.CompareOrdinal(ai[index], bi[index]);
            if (result != 0) return result;
        }
        return ai.Length.CompareTo(bi.Length);
    }

    internal static string FromTag(string tag)
    {
        if (!tag.StartsWith('v')) throw new CliException("invalid_release_version", 8);
        var version = tag[1..];
        Parse(version);
        return version;
    }

    private static Match Parse(string value)
    {
        if (value.Length > 128) throw new CliException("invalid_release_version", 8);
        var match = VersionPattern().Match(value);
        if (!match.Success || match.Groups[4].Value.Split('.').Any(id => id.Length > 1 && id[0] == '0' && id.All(char.IsAsciiDigit)))
            throw new CliException("invalid_release_version", 8);
        return match;
    }

    private static int Number(string a, string b) => a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);

    [GeneratedRegex(@"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}
