using Corfedo.Client.Authentication;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Corfedo.Cli.Authentication;

/// <summary>Stores whole session records in macOS Keychain. The lock directory contains no credentials.</summary>
[SupportedOSPlatform("macos")]
internal sealed class MacOSKeychainSessionStore : ICorfedoSessionStore
{
    private readonly string lockDirectory;

    /// <param name="lockDirectory">An absolute, private directory shared by processes using this store.</param>
    public MacOSKeychainSessionStore(string lockDirectory)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("This store requires macOS Keychain.");
        if (!Path.IsPathFullyQualified(lockDirectory)) throw new ArgumentException("Specify an absolute private lock directory.");
        this.lockDirectory = Path.GetFullPath(lockDirectory);
    }

    public async ValueTask<ICorfedoSessionTransaction> AcquireAsync(ConnectionBinding binding, CancellationToken cancellationToken = default)
    {
        var account = SessionLock.Identity(binding);
        return new Transaction(binding, account, await SessionLock.AcquireAsync(lockDirectory, account, cancellationToken).ConfigureAwait(false));
    }

    private static CliException StoreFailure() => new("credential_store_unavailable", 9);

    private sealed class Transaction(ConnectionBinding binding, string account, SafeFileHandle handle) : ICorfedoSessionTransaction
    {
        public ValueTask<CorfedoSessionRecord?> ReadAsync(CancellationToken cancellationToken = default)
            => new(Task.Run(() => Read(cancellationToken), cancellationToken));

        private CorfedoSessionRecord? Read(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            using var query = Query(account, returnData: true);
            var status = Native.SecItemCopyMatching(query.Value, out var data);
            if (status == -25300) return null;
            if (status != 0) throw StoreFailure();
            byte[]? bytes = null;
            try
            {
                var length = Native.CFDataGetLength(data);
                if (length is <= 0 or > 256 * 1024) throw StoreFailure();
                bytes = new byte[(int)length];
                Marshal.Copy(Native.CFDataGetBytePtr(data), bytes, 0, bytes.Length);
                return JsonSerializer.Deserialize(bytes, SessionJson.Default.CorfedoSessionRecord) ?? throw StoreFailure();
            }
            catch (JsonException) { throw StoreFailure(); }
            finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); Native.CFRelease(data); }
        }

        public ValueTask WriteAsync(CorfedoSessionRecord record, CancellationToken cancellationToken = default)
            => new(Task.Run(() => Write(record, cancellationToken), cancellationToken));

        private void Write(CorfedoSessionRecord record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (record.Binding != binding) throw new CliException("connection_mismatch", 3);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record, SessionJson.Default.CorfedoSessionRecord);
            try
            {
                if (bytes.Length > 256 * 1024) throw StoreFailure();
                using var query = Query(account);
                using var attributes = new DictionaryValue();
                attributes.Data("kSecValueData", bytes);
                var status = Native.SecItemUpdate(query.Value, attributes.Value);
                if (status == -25300)
                {
                    using var item = Query(account);
                    item.Data("kSecValueData", bytes);
                    item.Constant("kSecAttrAccessible", "kSecAttrAccessibleWhenUnlockedThisDeviceOnly");
                    status = Native.SecItemAdd(item.Value, IntPtr.Zero);
                }
                if (status != 0) throw new CliException("credential_persistence_uncertain", 9);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        public ValueTask DeleteAsync(CancellationToken cancellationToken = default)
            => new(Task.Run(() => Delete(cancellationToken), cancellationToken));

        private void Delete(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            using var query = Query(account);
            var status = Native.SecItemDelete(query.Value);
            if (status is not (0 or -25300)) throw StoreFailure();
        }

        public ValueTask DisposeAsync() { handle.Dispose(); return ValueTask.CompletedTask; }
    }

    private static DictionaryValue Query(string account, bool returnData = false)
    {
        var query = new DictionaryValue();
        query.Constant("kSecClass", "kSecClassGenericPassword");
        query.String("kSecAttrService", "com.corfedo.sdk.session.v1");
        query.String("kSecAttrAccount", account);
        query.Constant("kSecUseAuthenticationUI", "kSecUseAuthenticationUIFail");
        if (returnData) query.Boolean("kSecReturnData");
        return query;
    }

    private sealed class DictionaryValue : IDisposable
    {
        private readonly List<IntPtr> keys = [];
        private readonly List<IntPtr> values = [];
        private readonly List<IntPtr> owned = [];
        private IntPtr dictionary;
        internal IntPtr Value
        {
            get
            {
                if (dictionary != IntPtr.Zero) Native.CFRelease(dictionary);
                dictionary = Native.CFDictionaryCreate(IntPtr.Zero, keys.ToArray(), values.ToArray(), keys.Count,
                    NativeLibrary.GetExport(Native.CoreFoundation, "kCFTypeDictionaryKeyCallBacks"),
                    NativeLibrary.GetExport(Native.CoreFoundation, "kCFTypeDictionaryValueCallBacks"));
                if (dictionary == IntPtr.Zero) throw StoreFailure();
                return dictionary;
            }
        }
        internal void Constant(string key, string value) => Add(key, Native.Constant(value), false);
        internal void Boolean(string key) => Add(key, Marshal.ReadIntPtr(NativeLibrary.GetExport(Native.CoreFoundation, "kCFBooleanTrue")), false);
        internal void String(string key, string value) => Add(key, Native.CFStringCreateWithCString(IntPtr.Zero, value, 0x08000100), true);
        internal void Data(string key, byte[] value) => Add(key, Native.CFDataCreate(IntPtr.Zero, value, value.Length), true);
        private void Add(string key, IntPtr value, bool own)
        {
            if (value == IntPtr.Zero) throw StoreFailure();
            keys.Add(Native.Constant(key)); values.Add(value);
            if (own) owned.Add(value);
        }
        public void Dispose()
        {
            if (dictionary != IntPtr.Zero) Native.CFRelease(dictionary);
            foreach (var value in owned) Native.CFRelease(value);
        }
    }

    private static class Native
    {
        private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string Security = "/System/Library/Frameworks/Security.framework/Security";
        internal static readonly IntPtr CoreFoundation = NativeLibrary.Load(CF);
        private static readonly IntPtr security = NativeLibrary.Load(Security);
        internal static IntPtr Constant(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(security, name));
        [DllImport(Security)] internal static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);
        [DllImport(Security)] internal static extern int SecItemUpdate(IntPtr query, IntPtr attributes);
        [DllImport(Security)] internal static extern int SecItemAdd(IntPtr attributes, IntPtr result);
        [DllImport(Security)] internal static extern int SecItemDelete(IntPtr query);
        [DllImport(CF)] internal static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);
        [DllImport(CF)] internal static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, nint count, IntPtr keyCallbacks, IntPtr valueCallbacks);
        [DllImport(CF)] internal static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint length);
        [DllImport(CF)] internal static extern nint CFDataGetLength(IntPtr data);
        [DllImport(CF)] internal static extern IntPtr CFDataGetBytePtr(IntPtr data);
        [DllImport(CF)] internal static extern void CFRelease(IntPtr value);
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, RespectNullableAnnotations = true,
    AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(CorfedoSessionRecord))]
internal partial class SessionJson : JsonSerializerContext;
