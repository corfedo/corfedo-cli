using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Cli.Profiles;
using Corfedo.Client.Authentication;
using Microsoft.Win32.SafeHandles;

namespace Corfedo.Cli.Authentication.Linux;

/// <summary>
/// Stores session records and proof keys as files readable only by the user, under the profile directory's <c>sessions</c> and
/// <c>proof-keys</c> directories. The contents are not encrypted; file permissions protect them, as for API key files. Writes replace
/// a whole file by renaming a flushed temporary file, then flush the directory.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class FileCredentialStore(ProfileStore profiles, string lockDirectory) : ICorfedoSessionStore
{
    private const int RecordLimit = 256 * 1024, KeyLimit = 4 * 1024;

    public async ValueTask<ICorfedoSessionTransaction> AcquireAsync(ConnectionBinding binding, CancellationToken cancellationToken = default)
    {
        var account = SessionLock.Identity(binding);
        var handle = await SessionLock.AcquireAsync(lockDirectory, account, cancellationToken).ConfigureAwait(false);
        return new Transaction(binding, Path.Combine(profiles.DirectoryPath, "sessions"), account + ".json", handle);
    }

    internal static StoredDpopKey CreateProofKey(ProfileStore profiles, string tag)
    {
        var reference = Validate(new DpopKeyReference { Tag = tag, Kind = "file" });
        var key = SoftwareProofKey.Create();
        var bytes = key.Export();
        try
        {
            Write(KeyDirectory(profiles), tag + ".key", bytes, "credential_store_unavailable");
            return new(reference, key);
        }
        catch { key.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static CorfedoProofKey OpenProofKey(ProfileStore profiles, DpopKeyReference reference)
    {
        var bytes = Read(KeyDirectory(profiles), Validate(reference).Tag + ".key", KeyLimit)
            ?? throw new CliException("reauthorization_required", 3);
        try { return SoftwareProofKey.Import(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static void DeleteProofKey(ProfileStore profiles, DpopKeyReference reference)
        => Delete(KeyDirectory(profiles), Validate(reference).Tag + ".key");

    private static string KeyDirectory(ProfileStore profiles) => Path.Combine(profiles.DirectoryPath, "proof-keys");

    private static DpopKeyReference Validate(DpopKeyReference reference)
        => reference is { IsValid: true, Kind: "file" } ? reference : throw new CliException("invalid_profile_config", 9);

    private static byte[]? Read(string directory, string name, int limit)
    {
        try
        {
            SessionLock.RequirePrivateDirectory(directory);
            var path = Path.Combine(directory, name);
            var file = new FileInfo(path);
            if (file.LinkTarget is not null) throw StoreFailure();
            if (!file.Exists) return null;
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if ((File.GetUnixFileMode(handle) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0) throw StoreFailure();
            var length = RandomAccess.GetLength(handle);
            if (length is <= 0 || length > limit) throw StoreFailure();
            var bytes = new byte[length];
            if (RandomAccess.Read(handle, bytes, 0) != bytes.Length) { CryptographicOperations.ZeroMemory(bytes); throw StoreFailure(); }
            return bytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw StoreFailure(); }
    }

    private static void Write(string directory, string name, byte[] bytes, string failure)
    {
        string? temporary = null;
        try
        {
            SessionLock.RequirePrivateDirectory(directory);
            temporary = Path.Combine(directory, "." + name + "-" + Guid.NewGuid().ToString("N"));
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, Path.Combine(directory, name), overwrite: true);
            temporary = null;
            SessionLock.FlushDirectory(directory);
        }
        catch (CliException error) when (error.Code == "credential_store_unavailable") { throw new CliException(failure, 9); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new CliException(failure, 9); }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void Delete(string directory, string name)
    {
        try
        {
            SessionLock.RequirePrivateDirectory(directory);
            var path = Path.Combine(directory, name);
            if (!File.Exists(path) && new FileInfo(path).LinkTarget is null) return;
            File.Delete(path);
            SessionLock.FlushDirectory(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw StoreFailure(); }
    }

    private static CliException StoreFailure() => new("credential_store_unavailable", 9);

    private sealed class Transaction(ConnectionBinding binding, string directory, string name, SafeFileHandle handle) : ICorfedoSessionTransaction
    {
        public ValueTask<CorfedoSessionRecord?> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            var bytes = Read(directory, name, RecordLimit);
            if (bytes is null) return ValueTask.FromResult<CorfedoSessionRecord?>(null);
            try { return ValueTask.FromResult<CorfedoSessionRecord?>(JsonSerializer.Deserialize(bytes, SessionJson.Default.CorfedoSessionRecord) ?? throw StoreFailure()); }
            catch (JsonException) { throw StoreFailure(); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        public ValueTask WriteAsync(CorfedoSessionRecord record, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (record.Binding != binding) throw new CliException("connection_mismatch", 3);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record, SessionJson.Default.CorfedoSessionRecord);
            try
            {
                if (bytes.Length > RecordLimit) throw StoreFailure();
                Write(directory, name, bytes, "credential_persistence_uncertain");
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            Delete(directory, name);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() { handle.Dispose(); return ValueTask.CompletedTask; }
    }
}
