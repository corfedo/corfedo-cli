using System.Formats.Asn1;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Client.Authentication;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Cli.Authentication;

/// <summary>Permanent P-256 proof keys; private material stays in macOS Keychain.</summary>
internal static class MacOSDpopKeyStore
{
    internal static bool IsSecureEnclaveUnavailable(long status) => status is -34018 or -4;

    internal static StoredDpopKey Create(string tag, bool softwareOnly = false,
        Func<DpopKeyReference, StoredDpopKey>? create = null)
    {
        var reference = new DpopKeyReference { Tag = tag, Kind = softwareOnly ? "softwareKeychain" : "secureEnclave" };
        Validate(reference);
        try { return (create ?? CreateStoredKey)(reference); }
        catch (CliException error) when (!softwareOnly && error.Code == "proof_key_unavailable"
            && error.Data["status"] is long status && IsSecureEnclaveUnavailable(status))
        { return (create ?? CreateStoredKey)(reference with { Kind = "softwareKeychain" }); }
    }

    private static StoredDpopKey CreateStoredKey(DpopKeyReference reference)
    {
        RequireMacOS();
        var key = CreateNative(reference, out var status);
        if (key == IntPtr.Zero) throw Failure(status);
        try { return new(reference, new Key(key)); }
        catch
        {
            Native.CFRelease(key);
            Delete(reference);
            throw;
        }
    }

    internal static CorfedoProofKey Open(DpopKeyReference reference)
    {
        RequireMacOS(); Validate(reference);
        using var query = Query(reference);
        query.Boolean("kSecReturnRef", true);
        query.Constant("kSecMatchLimit", "kSecMatchLimitOne");
        var status = Native.SecItemCopyMatching(query.Value, out var key);
        if (status == -25300) throw new CliException("reauthorization_required", 3);
        if (status != 0) throw Failure(status);
        try { return new Key(key); }
        catch { Native.CFRelease(key); throw; }
    }

    internal static void Delete(DpopKeyReference reference)
    {
        RequireMacOS(); Validate(reference);
        using var query = Query(reference);
        var status = Native.SecItemDelete(query.Value);
        if (status is not (0 or -25300)) throw Failure(status);
    }

    private static IntPtr CreateNative(DpopKeyReference reference, out long status)
    {
        using var attributes = new DictionaryValue();
        attributes.Constant("kSecAttrKeyType", "kSecAttrKeyTypeECSECPrimeRandom");
        attributes.Number("kSecAttrKeySizeInBits", 256);
        attributes.Boolean("kSecAttrIsExtractable", false);
        using var privateAttributes = new DictionaryValue();
        privateAttributes.Boolean("kSecAttrIsPermanent", true);
        privateAttributes.Data("kSecAttrApplicationTag", Encoding.UTF8.GetBytes(reference.Tag));
        privateAttributes.Constant("kSecAttrAccessible", "kSecAttrAccessibleWhenUnlockedThisDeviceOnly");
        if (reference.Kind == "secureEnclave")
        {
            attributes.Constant("kSecAttrTokenID", "kSecAttrTokenIDSecureEnclave");
            attributes.Boolean("kSecUseDataProtectionKeychain", true);
            var access = Native.SecAccessControlCreateWithFlags(IntPtr.Zero,
                Native.Constant("kSecAttrAccessibleWhenUnlockedThisDeviceOnly"), 1UL << 30, out var error);
            status = ErrorStatus(error);
            if (access == IntPtr.Zero) return IntPtr.Zero;
            privateAttributes.Owned("kSecAttrAccessControl", access);
        }
        attributes.Borrowed("kSecPrivateKeyAttrs", privateAttributes.Value);
        var key = Native.SecKeyCreateRandomKey(attributes.Value, out var keyError);
        status = ErrorStatus(keyError);
        return key;
    }

    private static DictionaryValue Query(DpopKeyReference reference)
    {
        var query = new DictionaryValue();
        query.Constant("kSecClass", "kSecClassKey");
        query.Constant("kSecAttrKeyType", "kSecAttrKeyTypeECSECPrimeRandom");
        query.Constant("kSecAttrKeyClass", "kSecAttrKeyClassPrivate");
        query.Data("kSecAttrApplicationTag", Encoding.UTF8.GetBytes(reference.Tag));
        query.Constant("kSecUseAuthenticationUI", "kSecUseAuthenticationUIFail");
        if (reference.Kind == "secureEnclave") query.Boolean("kSecUseDataProtectionKeychain", true);
        return query;
    }

    private static long ErrorStatus(IntPtr error)
    {
        if (error == IntPtr.Zero) return 0;
        try
        {
            // Only OSStatus errors identify the approved unavailable cases.
            return Native.CFEqual(Native.CFErrorGetDomain(error), Native.CfConstant("kCFErrorDomainOSStatus"))
                ? Native.CFErrorGetCode(error) : long.MaxValue;
        }
        finally { Native.CFRelease(error); }
    }

    private static void RequireMacOS()
    { if (!OperatingSystem.IsMacOS()) throw new CliException("credential_store_unavailable", 9); }
    private static void Validate(DpopKeyReference reference)
    { if (!reference.IsValid) throw new CliException("invalid_profile_config", 9); }
    private static CliException Failure(long status)
    { var error = new CliException("proof_key_unavailable", 9); error.Data["status"] = status; return error; }

    private sealed class Key : CorfedoProofKey
    {
        private readonly object gate = new();
        private IntPtr handle;
        private readonly JsonWebKey publicJwk;
        internal Key(IntPtr handle)
        {
            this.handle = handle;
            // Checking the actual export API also qualifies the software key's non-extractability.
            var privateData = Native.SecKeyCopyExternalRepresentation(handle, out var privateError);
            var exportStatus = ErrorStatus(privateError);
            if (privateData != IntPtr.Zero)
            { Native.CFRelease(privateData); throw Failure(0); }
            if (exportStatus != -25316) throw Failure(exportStatus);
            var publicKey = Native.SecKeyCopyPublicKey(handle);
            if (publicKey == IntPtr.Zero) throw Failure(0);
            try
            {
                var data = Native.SecKeyCopyExternalRepresentation(publicKey, out var error);
                var status = ErrorStatus(error);
                if (data == IntPtr.Zero) throw Failure(status);
                try
                {
                    var bytes = Native.ReadData(data);
                    if (bytes.Length != 65 || bytes[0] != 4) throw Failure(0);
                    publicJwk = new() { Kty = "EC", Crv = "P-256",
                        X = Base64UrlEncoder.Encode(bytes.AsSpan(1, 32).ToArray()),
                        Y = Base64UrlEncoder.Encode(bytes.AsSpan(33, 32).ToArray()) };
                }
                finally { Native.CFRelease(data); }
            }
            finally { Native.CFRelease(publicKey); }
        }
        public override JsonWebKey PublicJwk => new() { Kty = publicJwk.Kty, Crv = publicJwk.Crv, X = publicJwk.X, Y = publicJwk.Y };
        public override byte[] Sign(ReadOnlySpan<byte> data)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(handle == IntPtr.Zero, this);
                var input = Native.CFDataCreate(IntPtr.Zero, data.ToArray(), data.Length);
                if (input == IntPtr.Zero) throw Failure(0);
                try
                {
                    var signature = Native.SecKeyCreateSignature(handle,
                        Native.Constant("kSecKeyAlgorithmECDSASignatureMessageX962SHA256"), input, out var error);
                    var status = ErrorStatus(error);
                    if (signature == IntPtr.Zero) throw Failure(status);
                    try { return RawSignature(Native.ReadData(signature)); }
                    finally { Native.CFRelease(signature); }
                }
                finally { Native.CFRelease(input); }
            }
        }
        public override void Dispose()
        { lock (gate) { if (handle != IntPtr.Zero) Native.CFRelease(handle); handle = IntPtr.Zero; } }
    }

    internal static byte[] RawSignature(byte[] der)
    {
        var reader = new AsnReader(der, AsnEncodingRules.DER);
        var sequence = reader.ReadSequence();
        var raw = new byte[64];
        Copy(sequence.ReadIntegerBytes().Span, raw.AsSpan(0, 32));
        Copy(sequence.ReadIntegerBytes().Span, raw.AsSpan(32, 32));
        sequence.ThrowIfNotEmpty(); reader.ThrowIfNotEmpty();
        return raw;
        static void Copy(ReadOnlySpan<byte> integer, Span<byte> destination)
        {
            if (integer.IsEmpty || (integer[0] & 0x80) != 0) throw new CryptographicException("Invalid ES256 signature.");
            if (integer.Length == 33 && integer[0] == 0) integer = integer[1..];
            if (integer.Length > 32) throw new CryptographicException("Invalid ES256 signature.");
            integer.CopyTo(destination[(32 - integer.Length)..]);
        }
    }

    private sealed class DictionaryValue : IDisposable
    {
        private readonly List<IntPtr> keys = [], values = [], owned = [];
        private IntPtr dictionary;
        internal IntPtr Value
        {
            get
            {
                if (dictionary != IntPtr.Zero) Native.CFRelease(dictionary);
                dictionary = Native.CFDictionaryCreate(IntPtr.Zero, keys.ToArray(), values.ToArray(), keys.Count,
                    NativeLibrary.GetExport(Native.CoreFoundation, "kCFTypeDictionaryKeyCallBacks"),
                    NativeLibrary.GetExport(Native.CoreFoundation, "kCFTypeDictionaryValueCallBacks"));
                if (dictionary == IntPtr.Zero) throw Failure(0);
                return dictionary;
            }
        }
        internal void Constant(string key, string value) => Borrowed(key, Native.Constant(value));
        internal void Boolean(string key, bool value) => Borrowed(key, Native.CfConstant(value ? "kCFBooleanTrue" : "kCFBooleanFalse"));
        internal void Data(string key, byte[] value) => Owned(key, Native.CFDataCreate(IntPtr.Zero, value, value.Length));
        internal void Number(string key, int value) => Owned(key, Native.CFNumberCreate(IntPtr.Zero, 3, ref value));
        internal void Owned(string key, IntPtr value) { Borrowed(key, value); owned.Add(value); }
        internal void Borrowed(string key, IntPtr value)
        { if (value == IntPtr.Zero) throw Failure(0); keys.Add(Native.Constant(key)); values.Add(value); }
        public void Dispose()
        { if (dictionary != IntPtr.Zero) Native.CFRelease(dictionary); foreach (var value in owned) Native.CFRelease(value); }
    }

    private static class Native
    {
        private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string Security = "/System/Library/Frameworks/Security.framework/Security";
        internal static readonly IntPtr CoreFoundation = NativeLibrary.Load(CF);
        private static readonly IntPtr security = NativeLibrary.Load(Security);
        internal static IntPtr Constant(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(security, name));
        internal static IntPtr CfConstant(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(CoreFoundation, name));
        internal static byte[] ReadData(IntPtr data)
        { var bytes = new byte[checked((int)CFDataGetLength(data))]; Marshal.Copy(CFDataGetBytePtr(data), bytes, 0, bytes.Length); return bytes; }
        [DllImport(Security)] internal static extern IntPtr SecKeyCreateRandomKey(IntPtr attributes, out IntPtr error);
        [DllImport(Security)] internal static extern IntPtr SecAccessControlCreateWithFlags(IntPtr allocator, IntPtr protection, ulong flags, out IntPtr error);
        [DllImport(Security)] internal static extern IntPtr SecKeyCopyPublicKey(IntPtr key);
        [DllImport(Security)] internal static extern IntPtr SecKeyCopyExternalRepresentation(IntPtr key, out IntPtr error);
        [DllImport(Security)] internal static extern IntPtr SecKeyCreateSignature(IntPtr key, IntPtr algorithm, IntPtr data, out IntPtr error);
        [DllImport(Security)] internal static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);
        [DllImport(Security)] internal static extern int SecItemDelete(IntPtr query);
        [DllImport(CF)] internal static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, nint count, IntPtr keyCallbacks, IntPtr valueCallbacks);
        [DllImport(CF)] internal static extern IntPtr CFNumberCreate(IntPtr allocator, int type, ref int value);
        [DllImport(CF)] internal static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint length);
        [DllImport(CF)] internal static extern nint CFDataGetLength(IntPtr data);
        [DllImport(CF)] internal static extern IntPtr CFDataGetBytePtr(IntPtr data);
        [DllImport(CF)] internal static extern IntPtr CFErrorGetDomain(IntPtr error);
        [DllImport(CF)] internal static extern nint CFErrorGetCode(IntPtr error);
        [DllImport(CF)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool CFEqual(IntPtr left, IntPtr right);
        [DllImport(CF)] internal static extern void CFRelease(IntPtr value);
    }
}
