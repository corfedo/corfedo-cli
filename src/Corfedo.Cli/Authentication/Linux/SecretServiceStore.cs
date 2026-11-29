using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Client.Authentication;
using Microsoft.Win32.SafeHandles;

namespace Corfedo.Cli.Authentication.Linux;

/// <summary>
/// Stores session records and proof keys in the Secret Service default collection (GNOME Keyring, KWallet and others) through the
/// system's libsecret. Storing an item with the same attributes replaces it whole. A locked collection is unlocked through the desktop's
/// prompt; without a desktop, a locked or missing collection fails at once.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class SecretServiceStore(string lockDirectory) : ICorfedoSessionStore
{
    private const int RecordLimit = 256 * 1024;
    private static readonly Schema Sessions = new("ai.corfedo.cli.session.v1", "account");
    private static readonly Schema ProofKeys = new("ai.corfedo.cli.dpop.v1", "tag");

    public async ValueTask<ICorfedoSessionTransaction> AcquireAsync(ConnectionBinding binding, CancellationToken cancellationToken = default)
    {
        var account = SessionLock.Identity(binding);
        return new Transaction(binding, account, await SessionLock.AcquireAsync(lockDirectory, account, cancellationToken).ConfigureAwait(false));
    }

    internal static StoredDpopKey CreateProofKey(string tag)
    {
        var reference = Validate(new DpopKeyReference { Tag = tag, Kind = "secretService" });
        var key = SoftwareProofKey.Create();
        var encoded = Array.Empty<byte>();
        var pkcs8 = key.Export();
        try
        {
            encoded = Encoding.ASCII.GetBytes(Convert.ToBase64String(pkcs8));
            if (!ProofKeys.Store(tag, "Corfedo CLI proof key", encoded)) throw StoreFailure();
            return new(reference, key);
        }
        catch { key.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(pkcs8); CryptographicOperations.ZeroMemory(encoded); }
    }

    internal static CorfedoProofKey OpenProofKey(DpopKeyReference reference)
    {
        var encoded = ProofKeys.Lookup(Validate(reference).Tag, 4 * 1024) ?? throw new CliException("reauthorization_required", 3);
        var pkcs8 = new byte[encoded.Length];
        try
        {
            if (!Convert.TryFromBase64Chars(Encoding.ASCII.GetString(encoded), pkcs8, out var length))
                throw new CliException("proof_key_unavailable", 9);
            return SoftwareProofKey.Import(pkcs8.AsSpan(0, length));
        }
        finally { CryptographicOperations.ZeroMemory(encoded); CryptographicOperations.ZeroMemory(pkcs8); }
    }

    internal static void DeleteProofKey(DpopKeyReference reference) => ProofKeys.Clear(Validate(reference).Tag);

    private static DpopKeyReference Validate(DpopKeyReference reference)
        => reference is { IsValid: true, Kind: "secretService" } ? reference : throw new CliException("invalid_profile_config", 9);

    private static CliException StoreFailure() => new("credential_store_unavailable", 9);

    private sealed class Transaction(ConnectionBinding binding, string account, SafeFileHandle handle) : ICorfedoSessionTransaction
    {
        public ValueTask<CorfedoSessionRecord?> ReadAsync(CancellationToken cancellationToken = default)
            => new(Task.Run(() => Read(cancellationToken), cancellationToken));

        private CorfedoSessionRecord? Read(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            var bytes = Sessions.Lookup(account, RecordLimit);
            if (bytes is null) return null;
            try { return JsonSerializer.Deserialize(bytes, SessionJson.Default.CorfedoSessionRecord) ?? throw StoreFailure(); }
            catch (JsonException) { throw StoreFailure(); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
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
                if (bytes.Length > RecordLimit) throw StoreFailure();
                if (!Sessions.Store(account, "Corfedo CLI session", bytes)) throw new CliException("credential_persistence_uncertain", 9);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        public ValueTask DeleteAsync(CancellationToken cancellationToken = default)
            => new(Task.Run(() => { cancellationToken.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(handle.IsClosed, this); Sessions.Clear(account); },
                cancellationToken));

        public ValueTask DisposeAsync() { handle.Dispose(); return ValueTask.CompletedTask; }
    }

    /// <summary>A libsecret schema with one string attribute identifying each item.</summary>
    private sealed class Schema(string name, string attribute)
    {
        private nint schema;

        /// <summary>Stores or replaces the item. Returns false when the service did not store it.</summary>
        internal bool Store(string value, string label, byte[] secret)
        {
            var text = new byte[secret.Length + 1];
            secret.CopyTo(text, 0);
            try
            {
                return Call(attributes =>
                {
                    var stored = Native.secret_password_storev_sync(Value, attributes, 0, label, text, 0, out var error) != 0;
                    if (error == 0) return stored;
                    Native.g_error_free(error);
                    return false;
                }, value);
            }
            finally { CryptographicOperations.ZeroMemory(text); }
        }

        /// <summary>Returns the item's secret, or null when no item exists.</summary>
        internal byte[]? Lookup(string value, int limit) => Call(attributes =>
        {
            var secret = Native.secret_password_lookupv_sync(Value, attributes, 0, out var error);
            if (error != 0) { Native.g_error_free(error); throw StoreFailure(); }
            if (secret == 0) return null;
            try
            {
                var length = 0;
                while (Marshal.ReadByte(secret, length) != 0) if (++length > limit) throw StoreFailure();
                if (length == 0) throw StoreFailure();
                var bytes = new byte[length];
                Marshal.Copy(secret, bytes, 0, length);
                return bytes;
            }
            finally { Native.secret_password_free(secret); } // libsecret clears the secret before freeing it.
        }, value);

        internal void Clear(string value) => Call(attributes =>
        {
            Native.secret_password_clearv_sync(Value, attributes, 0, out var error);
            if (error != 0) { Native.g_error_free(error); throw StoreFailure(); }
            return true;
        }, value);

        private nint Value
        {
            get
            {
                if (schema != 0) return schema;
                var types = Native.NewTable();
                var key = Marshal.StringToCoTaskMemUTF8(attribute);
                try
                {
                    Native.g_hash_table_insert(types, key, 0); // SECRET_SCHEMA_ATTRIBUTE_STRING
                    schema = Native.secret_schema_newv(name, 0, types);
                    return schema != 0 ? schema : throw StoreFailure();
                }
                finally { Native.g_hash_table_unref(types); Marshal.FreeCoTaskMem(key); }
            }
        }

        private T Call<T>(Func<nint, T> call, string value)
        {
            nint attributes = 0, key = 0, text = 0;
            try
            {
                attributes = Native.NewTable();
                key = Marshal.StringToCoTaskMemUTF8(attribute);
                text = Marshal.StringToCoTaskMemUTF8(value);
                Native.g_hash_table_insert(attributes, key, text);
                lock (Native.Gate) return call(attributes);
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { throw StoreFailure(); }
            finally
            {
                if (attributes != 0) Native.g_hash_table_unref(attributes);
                Marshal.FreeCoTaskMem(key); Marshal.FreeCoTaskMem(text);
            }
        }
    }

    private static class Native
    {
        private const string Glib = "libglib-2.0.so.0", Secret = "libsecret-1.so.0";
        internal static readonly object Gate = new();
        private static readonly Lazy<(nint Hash, nint Equal)> strings = new(() =>
        {
            var glib = NativeLibrary.Load(Glib);
            return (NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
        });

        internal static nint NewTable()
        {
            var table = g_hash_table_new(strings.Value.Hash, strings.Value.Equal);
            return table != 0 ? table : throw StoreFailure();
        }

        [DllImport(Glib)] private static extern nint g_hash_table_new(nint hash, nint equal);
        [DllImport(Glib)] internal static extern int g_hash_table_insert(nint table, nint key, nint value);
        [DllImport(Glib)] internal static extern void g_hash_table_unref(nint table);
        [DllImport(Glib)] internal static extern void g_error_free(nint error);
        [DllImport(Secret)] internal static extern nint secret_schema_newv([MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags, nint attributeTypes);
        [DllImport(Secret)] internal static extern int secret_password_storev_sync(nint schema, nint attributes, nint collection,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string label, byte[] password, nint cancellable, out nint error);
        [DllImport(Secret)] internal static extern nint secret_password_lookupv_sync(nint schema, nint attributes, nint cancellable, out nint error);
        [DllImport(Secret)] internal static extern int secret_password_clearv_sync(nint schema, nint attributes, nint cancellable, out nint error);
        [DllImport(Secret)] internal static extern void secret_password_free(nint password);
    }
}
