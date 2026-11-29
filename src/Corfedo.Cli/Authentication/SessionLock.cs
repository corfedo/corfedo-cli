using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Client.Authentication;
using Microsoft.Win32.SafeHandles;

namespace Corfedo.Cli.Authentication;

/// <summary>Cross-process exclusion for one session identity on macOS and Linux: an exclusive flock on a per-identity directory inside a
/// private lock directory. Lock directories contain no credentials.</summary>
[UnsupportedOSPlatform("windows")]
internal static class SessionLock
{
    /// <summary>The storage identity of a connection. Length prefixes prevent ambiguous identifiers; aliases and deployment URLs are not
    /// storage identities.</summary>
    internal static string Identity(ConnectionBinding binding)
    {
        var fields = new[] { binding.Issuer, binding.ClientId, binding.Resource, binding.ClientConnectionId.ToString("D") };
        var identity = string.Concat(fields.Select(field => $"{Encoding.UTF8.GetByteCount(field)}:{field}"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    /// <summary>Creates <paramref name="path"/> for the user only and rejects symbolic links in it or its parents, and group or other
    /// access to it.</summary>
    internal static void RequirePrivateDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw StoreFailure();
        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            if (directory.LinkTarget is not null) throw StoreFailure();
        if ((File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0) throw StoreFailure();
    }

    /// <summary>Waits for the identity's lock. Disposing the handle releases it.</summary>
    internal static async ValueTask<SafeFileHandle> AcquireAsync(string lockDirectory, string identity, CancellationToken cancellationToken)
    {
        SafeFileHandle? handle = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequirePrivateDirectory(lockDirectory);
            // Pin the directory and refuse symbolic links for both directory and lock entry.
            using var directoryHandle = Native.OpenDirectory(lockDirectory) ?? throw StoreFailure();
            var lockName = identity + ".lock";
            if (Native.MakeDirectory(directoryHandle, lockName) != 0 && Marshal.GetLastPInvokeError() != Native.AlreadyExists) throw StoreFailure();
            handle = Native.OpenDirectory(directoryHandle, lockName) ?? throw StoreFailure();
            while (Native.TryLock(handle) != 0)
            {
                if (Marshal.GetLastPInvokeError() != Native.WouldBlock) throw StoreFailure();
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
            return handle;
        }
        catch (OperationCanceledException) { handle?.Dispose(); throw; }
        catch { handle?.Dispose(); throw StoreFailure(); }
    }

    /// <summary>Flushes a directory's entries, making a completed rename or deletion in it durable.</summary>
    internal static void FlushDirectory(string path)
    {
        using var directory = Native.OpenDirectory(path) ?? throw StoreFailure();
        if (Native.Flush(directory) != 0) throw StoreFailure();
    }

    private static CliException StoreFailure() => new("credential_store_unavailable", 9);

    private static class Native
    {
        // Flag and error values differ between Darwin and Linux, and between Linux architectures.
        private static readonly int NoFollow = OperatingSystem.IsMacOS() ? 0x100
            : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x8000 : 0x20000;
        private static readonly int DirectoryOnly = OperatingSystem.IsMacOS() ? 0x100000
            : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x4000 : 0x10000;
        private static readonly int CloseOnExec = OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
        internal static readonly int WouldBlock = OperatingSystem.IsMacOS() ? 35 : 11;
        internal const int AlreadyExists = 17;
        private const int Exclusive = 2, NonBlocking = 4, Private = 0x1C0; // LOCK_EX, LOCK_NB, 0700

        internal static SafeFileHandle? OpenDirectory(string path) => Handle(OperatingSystem.IsMacOS()
            ? Darwin.open(path, NoFollow | DirectoryOnly | CloseOnExec) : Linux.open(path, NoFollow | DirectoryOnly | CloseOnExec));
        internal static SafeFileHandle? OpenDirectory(SafeFileHandle directory, string name) => Handle(OperatingSystem.IsMacOS()
            ? Darwin.openat(Fd(directory), name, NoFollow | DirectoryOnly | CloseOnExec)
            : Linux.openat(Fd(directory), name, NoFollow | DirectoryOnly | CloseOnExec));
        internal static int MakeDirectory(SafeFileHandle directory, string name)
            => OperatingSystem.IsMacOS() ? Darwin.mkdirat(Fd(directory), name, Private) : Linux.mkdirat(Fd(directory), name, Private);
        internal static int TryLock(SafeFileHandle handle)
            => OperatingSystem.IsMacOS() ? Darwin.flock(Fd(handle), Exclusive | NonBlocking) : Linux.flock(Fd(handle), Exclusive | NonBlocking);
        internal static int Flush(SafeFileHandle handle) => OperatingSystem.IsMacOS() ? Darwin.fsync(Fd(handle)) : Linux.fsync(Fd(handle));
        private static int Fd(SafeFileHandle handle) => (int)handle.DangerousGetHandle();
        private static SafeFileHandle? Handle(int fd) => fd < 0 ? null : new SafeFileHandle(fd, ownsHandle: true);

        // open/openat have a variadic mode argument; only the non-creating forms are used.
        private static class Darwin
        {
            private const string Library = "libSystem.B.dylib";
            [DllImport(Library, SetLastError = true)] internal static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
            [DllImport(Library, SetLastError = true)] internal static extern int openat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
            [DllImport(Library, SetLastError = true)] internal static extern int mkdirat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
            [DllImport(Library, SetLastError = true)] internal static extern int flock(int descriptor, int operation);
            [DllImport(Library, SetLastError = true)] internal static extern int fsync(int descriptor);
        }

        private static class Linux
        {
            private const string Library = "libc.so.6";
            [DllImport(Library, SetLastError = true)] internal static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
            [DllImport(Library, SetLastError = true)] internal static extern int openat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
            [DllImport(Library, SetLastError = true)] internal static extern int mkdirat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
            [DllImport(Library, SetLastError = true)] internal static extern int flock(int descriptor, int operation);
            [DllImport(Library, SetLastError = true)] internal static extern int fsync(int descriptor);
        }
    }
}
