using System;
using System.IO;
using System.Runtime.InteropServices;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    /// <summary>
    /// A device sync that reports its failures. On Unix, released .NET runtimes lose every
    /// fsync error: SystemNative_FSync assigns <c>fsync(fd) &lt; 0</c> instead of the result
    /// (fixed only in dotnet/runtime#124725), and the managed layer additionally ignores
    /// EROFS/EINVAL/ENOTSUP. FileStream.Flush(true) therefore reports success after EIO.
    /// Unix handles are synced here directly: F_FULLFSYNC on macOS (falling back to fsync
    /// only where F_FULLFSYNC is unsupported), fsync elsewhere. Windows keeps FlushFileBuffers, which throws.
    /// </summary>
    internal static class NativeFileSync
    {
        private const int EINTR = 4;
        private const int EINVAL = 22;
        private const int ENOTTY = 25;
        private const int ENOTSUP_BSD = 45;
        private const int EOPNOTSUPP_BSD = 102;
        private const int F_FULLFSYNC = 51;
        private const int O_RDONLY = 0;

        private static readonly bool _windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private static readonly bool _macOS = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        private static readonly bool _bsd = _macOS || RuntimeInformation.IsOSPlatform(OSPlatform.Create("FREEBSD"));
        private static volatile bool _nativeUnavailable;

#if DEBUG || TESTING
        /// <summary>Test hook: returns the errno a native sync of this file reports (0 = success).</summary>
        internal static Func<string, int> SimulateErrno;

        /// <summary>Test hook: returns the errno a sync of this directory reports (0 = success), on every platform.</summary>
        internal static Func<string, int> SimulateDirectoryErrno;

        /// <summary>Test hook: behave as if no C library could be bound (file syncs go through Flush(true)).</summary>
        internal static volatile bool SimulateRuntimeSync;

        /// <summary>
        /// Test hook, consulted once per native attempt (open, fsync, F_FULLFSYNC) on this path: true makes
        /// that attempt fail with EINTR instead of calling the C library.
        /// </summary>
        internal static Func<string, bool> SimulateInterrupt;
#endif

        // EINTR means "nothing happened, try again", but a signal storm (or a handler that keeps
        // re-arming) must not hold the WAL writer, checkpoint or close forever. Past this budget
        // the interruption is a failed sync: the caller's write-failure path stops the database.
        internal const int InterruptAttempts = 1000;
        internal static readonly TimeSpan InterruptBudget = TimeSpan.FromSeconds(10);

        internal static void FlushToDisk(FileStream stream)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("SimulateErrno");
            var simulate = SimulateErrno;
            if (simulate != null)
            {
                stream.Flush(true);
                var file = SharedFileHandles.PathOf(stream);
                var injected = simulate(file);
                if (injected != 0) throw new FileSyncException(file, injected, _bsd);
                return;
            }
#endif
            // A caller's FileStream subclass that overrides Flush(bool) defines its own sync.
            if (_windows || _nativeUnavailable || RuntimeSyncSimulated || OverridesFlush(stream))
            {
                try { stream.Flush(true); }
                catch (Exception ex) when (MarkFailedSync(ex)) { throw; }
                return;
            }

            if (!NativeLibc.TryGet(out var fsync, out var fcntl))
            {
                // No resolvable C library: keep the runtime's sync, which cannot report
                // failures. Observable through UsesRuntimeSync.
                _nativeUnavailable = true;
                stream.Flush(true);
                return;
            }

            // Push managed buffers to the OS, then sync the descriptor ourselves.
            stream.Flush(false);
            var path = SharedFileHandles.PathOf(stream);
            var errno = Sync(stream.SafeFileHandle, path, fsync, fcntl);
            if (errno != 0) throw new FileSyncException(path, errno, _bsd);
        }

        private const string FailedSyncDataKey = "LiteDB.FailedSync";

        /// <summary>
        /// For an exception filter, always false. A stream's own flush first writes its buffer and then syncs, and
        /// says the same for both. A full disk refuses the write; anything else counts as a sync that failed.
        /// </summary>
        internal static bool MarkFailedSync(Exception error)
        {
            if (!IsDiskFull(error)) error.Data[FailedSyncDataKey] = true;
            return false;
        }

        /// <summary>
        /// A device did not save what it was asked to sync: what was written may exist only in the OS cache, and a
        /// later sync that succeeds does not prove it saved. Not storage that cannot sync at all (#2242).
        /// </summary>
        internal static bool IsFailedSync(Exception error)
        {
            if (error == null) return false;
            if (error is AggregateException several)
            {
                foreach (var inner in several.InnerExceptions) if (IsFailedSync(inner)) return true;
                return false;
            }
            return (error is FileSyncException sync ? !sync.IsUnsupported : error.Data.Contains(FailedSyncDataKey)) || IsFailedSync(error.InnerException);
        }

        private static bool IsDiskFull(Exception error)
        {
            if (!(error is IOException)) return false;
            var code = error.HResult & 0xFFFF;
            // ERROR_HANDLE_DISK_FULL, ERROR_DISK_FULL, ERROR_DISK_QUOTA_EXCEEDED; on Unix ENOSPC and EDQUOT.
            if (error.HResult < 0) return code == 0x27 || code == 0x70 || code == 0x50F;
            return !_windows && (code == 28 || code == (_bsd ? 69 : 122));
        }

        // Only exact FileStreams use this path. Their managed buffers have already
        // been flushed under the WAL writer monitor; this touches the descriptor
        // only, allowing another writer to append while the device sync runs.
        internal static void FlushDevice(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string path)
        {
#if NET8_0_OR_GREATER
            if (_windows) RandomAccess.FlushToDisk(handle);
            else if (NativeLibc.TryGet(out var fsync, out var fcntl))
            {
                var errno = Sync(handle, path, fsync, fcntl);
                if (errno != 0) throw new FileSyncException(path, errno, _bsd);
            }
            else throw FileSyncException.Unavailable(path);
#if DEBUG || TESTING
            Reachability.FaultPoint("SimulateErrno");
            var injected = SimulateErrno?.Invoke(path) ?? 0;
            if (injected != 0) throw new FileSyncException(path, injected, _bsd);
#endif
#else
            throw new NotSupportedException();
#endif
        }

        private static bool OverridesFlush(FileStream stream)
        {
            var type = stream.GetType();
            if (type == typeof(FileStream)) return false;
            if (_overrides.TryGetValue(type, out var overrides)) return overrides;
            // Bind the actual virtual slot. This also works under trimming without discovering
            // arbitrary methods on the caller's type, and ignores unrelated hidden Flush methods.
            return _overrides.GetOrAdd(type,
                new Action<bool>(stream.Flush).Method.DeclaringType != typeof(FileStream));
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> _overrides =
            new System.Collections.Concurrent.ConcurrentDictionary<Type, bool>();

        /// <summary>
        /// True when Unix device syncs go through the runtime's Flush(true), which reports
        /// no errors, because no C library could be bound. Always false on Windows. Such a
        /// sync is still attempted, but it cannot prove durability.
        /// </summary>
        internal static bool UsesRuntimeSync =>
            RuntimeSyncSimulated || (!_windows && (_nativeUnavailable || NativeLibc.LibraryName == null));

#if DEBUG || TESTING
        private static bool RuntimeSyncSimulated => SimulateRuntimeSync;
#else
        private const bool RuntimeSyncSimulated = false;
#endif

        /// <summary>
        /// Make the entries of <paramref name="directory"/> durable (Unix: the same sync as for a file).
        /// Syncing a file does not persist a newly created name there. Windows needs nothing: the
        /// file's FlushFileBuffers commits NTFS metadata, including the creation. Without a C
        /// library the sync cannot run, which is reported like storage that cannot sync.
        /// </summary>
        internal static void SyncDirectory(string directory)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("SimulateDirectoryErrno");
            var simulate = SimulateDirectoryErrno;
            if (simulate != null)
            {
                var injected = simulate(directory);
                if (injected != 0) throw new FileSyncException(directory, injected, _bsd);
                return;
            }
#endif
            if (_windows) return;
            if (RuntimeSyncSimulated || !NativeLibc.TryGetDirectorySync(out var open, out var fsync, out var close))
                throw FileSyncException.Unavailable(directory);

            var descriptor = -1;
            var opened = Retry(directory, () => descriptor = open(directory, O_RDONLY));
            if (opened != 0) throw new FileSyncException(directory, opened, _bsd);
            try
            {
                NativeLibc.FcntlCall fcntl = null;
                if (_macOS) NativeLibc.TryGet(out _, out fcntl);
                var failure = Sync(descriptor, directory, fsync, fcntl);
                if (failure != 0) throw new FileSyncException(directory, failure, _bsd);
            }
            finally { close(descriptor); }
        }

        private static int Sync(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string path, NativeLibc.FsyncCall fsync, NativeLibc.FcntlCall fcntl)
        {
            var added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                return Sync(handle.DangerousGetHandle().ToInt32(), path, fsync, fcntl);
            }
            finally
            {
                if (added) handle.DangerousRelease();
            }
        }

        private static int Sync(int descriptor, string path, NativeLibc.FsyncCall fsync, NativeLibc.FcntlCall fcntl)
        {
            if (_macOS && fcntl != null)
            {
                // Fall back to fsync only where F_FULLFSYNC is unsupported (some file
                // systems and handles). A genuine device error must not be hidden by an
                // fsync that may only reach the drive's write cache.
                var full = Retry(path, () => fcntl(descriptor, F_FULLFSYNC));
                if (full != ENOTSUP_BSD && full != EOPNOTSUPP_BSD && full != EINVAL && full != ENOTTY) return full;
            }
            return Retry(path, () => fsync(descriptor));
        }

        // Runs a native call that returns -1 and sets errno on failure. Returns 0 on success, else the
        // errno; EINTR only once the interruption budget (attempts or monotonic time) is spent.
        internal static int Retry(string path, Func<int> call)
        {
            long started = 0;
            for (var attempt = 1; ; attempt++)
            {
                int errno;
                if (Interrupted(path)) errno = EINTR;
                else if (call() >= 0) return 0;
                else errno = Marshal.GetLastWin32Error();
                if (errno != EINTR) return errno;
                if (attempt == 1) started = System.Diagnostics.Stopwatch.GetTimestamp();
                else if (attempt >= InterruptAttempts || System.Diagnostics.Stopwatch.GetTimestamp() - started >=
                    (long)(InterruptBudget.TotalSeconds * System.Diagnostics.Stopwatch.Frequency))
                    return EINTR;
            }
        }

        private static bool Interrupted(string path)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("SimulateInterrupt");
            return SimulateInterrupt?.Invoke(path) == true;
#else
            return false;
#endif
        }

    }

    /// <summary>A failed device sync of a file, carrying the raw errno as HResult.</summary>
    internal sealed class FileSyncException : IOException
    {
        private const int EINVAL = 22;
        private const int ENFILE = 23;
        private const int EMFILE = 24;
        private const int ENOTSUP_BSD = 45;
        private const int EOPNOTSUPP_BSD = 102;
        private const int ENOTSUP_LINUX = 95;

        internal FileSyncException(string path, int errno, bool bsd)
            : base(errno == 4
                ? $"Device sync of '{path}' failed: interrupted (EINTR) beyond the retry budget."
                : $"Device sync of '{path}' failed (errno {errno}).", errno)
        {
            Errno = errno;
            IsOutOfDescriptors = errno == ENFILE || errno == EMFILE;
            IsUnsupported = errno == EINVAL ||
                (bsd ? errno == ENOTSUP_BSD || errno == EOPNOTSUPP_BSD : errno == ENOTSUP_LINUX);
        }

        private FileSyncException(string message) : base(message)
        {
            IsUnsupported = true;
        }

        /// <summary>No C library to issue the sync with: treated as storage that cannot sync.</summary>
        internal static FileSyncException Unavailable(string path) =>
            new FileSyncException($"Cannot sync '{path}': no C library could be bound.");

        internal int Errno { get; }

        /// <summary>The system or the process had no free descriptor to open the directory with.</summary>
        internal bool IsOutOfDescriptors { get; }

        /// <summary>
        /// True when the answer means "this file cannot be synced" (#2242), not that a sync failed. EROFS is a failure:
        /// LiteDB syncs what it has just written, so the system made the file system read-only after an error, and
        /// drops what it had not stored.
        /// </summary>
        internal bool IsUnsupported { get; }
    }
}
