using System.Security.Cryptography;
using System.Text;
using Corfedo.Cli.Authentication.Linux;
using Corfedo.Cli.Profiles;
using Corfedo.Client.Authentication;

namespace Corfedo.Cli.Authentication;

/// <summary>A human profile's proof key. <see cref="Kind"/> also names the store that holds the profile's session.</summary>
internal sealed record DpopKeyReference
{
    internal const string Prefix = "com.corfedo.cli.dpop.";
    public required string Tag { get; init; }
    public required string Kind { get; init; }
    internal bool IsValid => Kind is "secureEnclave" or "softwareKeychain" or "secretService" or "file" && Tag is { } tag
        && tag.StartsWith(Prefix, StringComparison.Ordinal) && tag.Length == Prefix.Length + 64
        && tag.AsSpan(Prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0;

    internal static string NewTag(Uri apiBaseUri, string profile)
        => Prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            apiBaseUri.AbsoluteUri + "\n" + profile + "\n" + Guid.NewGuid().ToString("N"))));
}

internal sealed record StoredDpopKey(DpopKeyReference Reference, CorfedoProofKey Key) : IDisposable
{
    public void Dispose() => Key.Dispose();
}

/// <summary>
/// Protected storage for human sessions and their proof keys. Login chooses the store and records it as the proof key's kind; later
/// processes use that store only, and fail when it is unreachable instead of reading or writing credentials elsewhere.
/// </summary>
internal static class CredentialStores
{
    /// <summary>Creates a proof key in the system's store: macOS Keychain; on Linux, the Secret Service when it accepts the key without
    /// help, such as an unlocked desktop keyring, and otherwise a file readable only by the user.</summary>
    internal static StoredDpopKey CreateProofKey(ProfileStore profiles, string tag)
    {
        if (OperatingSystem.IsMacOS()) return MacOSDpopKeyStore.Create(tag);
        if (!OperatingSystem.IsLinux()) throw Unavailable();
        try { return SecretServiceStore.CreateProofKey(tag); }
        catch (CliException error) when (error.Code == "credential_store_unavailable") { return FileCredentialStore.CreateProofKey(profiles, tag); }
    }

    internal static CorfedoProofKey OpenProofKey(ProfileStore profiles, DpopKeyReference key) => key.Kind switch
    {
        "secureEnclave" or "softwareKeychain" when OperatingSystem.IsMacOS() => MacOSDpopKeyStore.Open(key),
        "secretService" when OperatingSystem.IsLinux() => SecretServiceStore.OpenProofKey(key),
        "file" when OperatingSystem.IsLinux() => FileCredentialStore.OpenProofKey(profiles, key),
        _ => throw Unavailable()
    };

    internal static void DeleteProofKey(ProfileStore profiles, DpopKeyReference key)
    {
        switch (key.Kind)
        {
            case "secureEnclave" or "softwareKeychain" when OperatingSystem.IsMacOS(): MacOSDpopKeyStore.Delete(key); break;
            case "secretService" when OperatingSystem.IsLinux(): SecretServiceStore.DeleteProofKey(key); break;
            case "file" when OperatingSystem.IsLinux(): FileCredentialStore.DeleteProofKey(profiles, key); break;
            default: throw Unavailable();
        }
    }

    internal static ICorfedoSessionStore Sessions(ProfileStore profiles, DpopKeyReference key)
    {
        var locks = Path.Combine(profiles.DirectoryPath, "session-locks");
        return key.Kind switch
        {
            "secureEnclave" or "softwareKeychain" when OperatingSystem.IsMacOS() => new MacOSKeychainSessionStore(locks),
            "secretService" when OperatingSystem.IsLinux() => new SecretServiceStore(locks),
            "file" when OperatingSystem.IsLinux() => new FileCredentialStore(profiles, locks),
            _ => throw Unavailable()
        };
    }

    /// <summary>Whether two proof keys keep their sessions in the same store.</summary>
    internal static bool SameStore(DpopKeyReference left, DpopKeyReference right) => Store(left) == Store(right);

    /// <summary>The store's name for people: macOS Keychain, Secret Service or file.</summary>
    internal static string Describe(DpopKeyReference key) => Store(key) switch
    {
        "keychain" => "macOS Keychain",
        "secretService" => "Secret Service",
        _ => "file readable only by you"
    };

    internal static string Store(DpopKeyReference key) => key.Kind is "secureEnclave" or "softwareKeychain" ? "keychain" : key.Kind;

    internal static bool Available => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    private static CliException Unavailable() => new("credential_store_unavailable", 9);
}
