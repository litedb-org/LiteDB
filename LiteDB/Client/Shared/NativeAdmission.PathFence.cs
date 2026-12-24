using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace LiteDB.Client.Shared
{
    internal sealed partial class NativeAdmission
    {
        private const string PathLockRequirement =
            "Database creation, maintenance and replacement on Unix exclude other processes";

#if DEBUG || TESTING
        internal static TimeSpan PathTimeout = TimeSpan.FromSeconds(5); // tests of a refusal shorten the bound
#else
        internal static readonly TimeSpan PathTimeout = TimeSpan.FromSeconds(5);
#endif

        /// <summary>
        /// The file whose exclusive flock is the cross-process half of the path fence on Unix:
        /// <c>.litedb-admission/path-&lt;sha1 of the canonical path&gt;.lock</c> below the canonical
        /// parent. A path-keyed name, because the fence also covers a database that does not exist yet.
        /// </summary>
        internal static string PathLockFilename(string canonical) =>
            Path.Combine(Path.GetDirectoryName(canonical), ".litedb-admission",
                "path-" + SharedMutexNameFactory.CreateUsingSha1(canonical) + ".lock");

        /// <summary>
        /// Fences one canonical path across processes: database creation, Direct maintenance,
        /// rebuild replacement and mapped recovery. The named mutex orders this process's threads,
        /// and on Windows it is machine-wide. On Unix a named mutex is shared only among processes
        /// with the same runtime backing store, and under Native AOT not even that: it is process-local.
        /// So on Unix the owner also takes an exclusive flock on <see cref="PathLockFilename"/> after the
        /// mutex and drops it before the mutex, as <see cref="SharedMainMutex"/> does with
        /// <c>&lt;database&gt;-lock</c>. Every runtime takes the flock, so a JIT and a Native AOT process,
        /// or two processes with different mutex stores, exclude each other. Within one mutex domain the
        /// flock is always free when the mutex is acquired.
        /// </summary>
        internal sealed class PathMutex : IDisposable
        {
            private readonly Mutex _mutex;
            private readonly SharedLockFile _file;

            /// <param name="lockFile">False: keep the mutex alone and leave the lock file untouched
            /// (see <see cref="EnterOpenPath"/>).</param>
            /// <param name="wait">How long to wait for the fence; <see cref="PathTimeout"/> when not given.</param>
            internal PathMutex(string filename, bool readOnly, bool lockFile = true, TimeSpan? wait = null)
            {
                var timeout = wait ?? PathTimeout;
                _mutex = SharedMutexFactory.CreateFileFenced("LiteDB.Admission.Path." + SharedMutexNameFactory.CreateUsingSha1(filename));
                try
                {
                    var waited = Stopwatch.StartNew();
                    try { if (!SharedNamedMutexWait.WaitOne(_mutex, timeout)) throw PathBusy(); }
                    catch (AbandonedMutexException) { }
                    if (lockFile)
                    {
                        try { _file = EnterPathLock(filename, timeout - waited.Elapsed, readOnly); }
                        catch { _mutex.ReleaseMutex(); throw; }
                    }
                    FencesCreation = lockFile || RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                }
                catch { _mutex.Dispose(); throw; }
            }

            /// <summary>False when the cross-process half was skipped on Unix: the holder must not create
            /// the database (or anything else) at this path.</summary>
            internal bool FencesCreation { get; }

            public void Dispose()
            {
                try { if (_file != null) ExitPathLock(_file); }
                finally { try { _mutex.ReleaseMutex(); } finally { _mutex.Dispose(); } }
            }
        }

        /// <param name="readOnly">A read-only open, which creates and replaces nothing: where the path lock
        /// file cannot be created (no create right, read-only file system) it keeps the mutex alone.</param>
        internal static IDisposable EnterPath(string filename, bool readOnly = false) =>
            new PathMutex(DatabaseFileIdentity.CanonicalPath(filename), readOnly);

        /// <summary>
        /// The path fence of an ordinary Shared open, which creates nothing unless the database is missing.
        /// It takes the lock file only where it already exists (creation, maintenance or replacement made it
        /// for this directory) or where this open will create the database. Otherwise it keeps the mutex
        /// alone, so a refused or read-only open of an existing database leaves no new file, as before the
        /// lock file existed. Such an open cannot create the database: <see cref="PathMutex.FencesCreation"/>
        /// is false, and a database that disappears under it (a replacement in progress in another process,
        /// which holds the lock file) is refused as busy instead of being created afresh. Every operation that
        /// replaces files takes the lock file itself, and its native admission on both inodes refuses this
        /// open's admission while it runs.
        /// </summary>
        internal static PathMutex EnterOpenPath(string filename, bool readOnly, bool create)
        {
            var canonical = DatabaseFileIdentity.CanonicalPath(filename);
            var lockFile = System.IO.File.Exists(PathLockFilename(canonical)) || (!readOnly && create && !System.IO.File.Exists(canonical));
            return new PathMutex(canonical, readOnly, lockFile);
        }

        /// <summary>
        /// The path fence for a look at a rebuild's guard: it creates nothing. The native registry gate comes after
        /// the fence in the lock order, so a caller inside it does not wait: a rebuild that runs is busy at once.
        /// Null on a platform without the fence.
        /// </summary>
        internal static IDisposable EnterPathOfRebuild(string canonical) => !DatabaseFileIdentity.SupportedFor(canonical) ? null :
            new PathMutex(canonical, readOnly: true, lockFile: System.IO.File.Exists(PathLockFilename(canonical)),
                wait: Monitor.IsEntered(Gate) ? TimeSpan.Zero : PathTimeout);

        // The mutex is recursive (Maintain -> Rebuild -> LockReplacement), but a second descriptor's
        // flock would conflict with the owner's own. Holding the mutex excludes every other thread of
        // this process, so a lock file present here belongs to this owner and is entered recursively.
        // Removed before the mutex is released.
        private static readonly System.Collections.Generic.Dictionary<string, SharedLockFile> PathLocks =
            new System.Collections.Generic.Dictionary<string, SharedLockFile>(StringComparer.Ordinal);

        private static void ExitPathLock(SharedLockFile file)
        {
            lock (PathLocks)
            {
                file.Exit();
                if (!file.IsHeld && PathLocks.TryGetValue(file.Path, out var current) && ReferenceEquals(current, file))
                    PathLocks.Remove(file.Path);
            }
        }

        private const string BusyKey = "LiteDB.NativeAdmission.PathBusy";

        internal static IOException PathBusy()
        {
            var busy = new IOException("Database admission is busy; retry opening.");
            busy.Data[BusyKey] = true;
            return busy;
        }

        // Null (the mutex alone) on Windows, and where the lock file cannot serve:
        // - no flock on the file system: such storage also has no native admission (D-23);
        // - the database directory is not writable by this process, or is read-only: this process can
        //   create neither the database nor a replacement there, which is what the fence's cross-process
        //   half orders, so it keeps the fence it had before the lock file existed (an explicit checkpoint
        //   of an existing WAL still works); a read-only open also when only the lock file cannot be made;
        // - any other failure on storage that cannot hold native admission (network, virtual, unknown): an
        //   open there is refused, or opted in (D-23), and such storage has no native admission for the fence
        //   to agree with.
        // A holder in another process is never a fallback: it refuses as busy.
        private static SharedLockFile EnterPathLock(string canonical, TimeSpan timeout, bool readOnly)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return null;
            var path = PathLockFilename(canonical);
            lock (PathLocks)
            {
                if (PathLocks.TryGetValue(path, out var held) && held.IsHeld)
                {
                    held.Enter(TimeSpan.Zero);
                    return held;
                }
            }
            try
            {
                try { AdmissionDirectory.Ensure(Path.GetDirectoryName(path)); }
                catch (Exception error) when (CannotCreate(error)) { return null; }
                var file = new SharedLockFile(path, AdmissionDirectory.CreateLockFile, PathLockRequirement, strict: true);
                try
                {
                    if (!file.Enter(timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero)) throw PathBusy();
                }
                catch (IOException error) when (error.Data[SharedLockFile.ErrnoKey] is int errno && FlockUnsupported(errno))
                {
                    return null;
                }
                catch (IOException error) when (readOnly && error.InnerException != null && CannotCreate(error.InnerException))
                {
                    // SharedLockFile could not create the file; it reopens an existing one with read access only.
                    return null;
                }
                lock (PathLocks) PathLocks[path] = file;
                return file;
            }
            catch (Exception error) when (!(error.Data[BusyKey] is bool) && OnUnqualifiedStorage(canonical))
            {
                return null;
            }
        }

        private static bool OnUnqualifiedStorage(string canonical)
        {
            try
            {
                using var directory = DatabaseFileIdentity.OpenDirectory(Path.GetDirectoryName(canonical));
                return DatabaseVolumePolicy.Classify(directory, canonical).Class != StorageClass.Native;
            }
            catch (Exception) { return false; }
        }

        // No create right, or a read-only file system (EROFS, raised as an IOException carrying the errno).
        private static bool CannotCreate(Exception error) =>
            error is UnauthorizedAccessException || (error is IOException && (error.HResult & 0xffff) == 30);

        // ENOLCK, ENOSYS, EOPNOTSUPP (and ENOTSUP on the BSDs).
        private static bool FlockUnsupported(int errno) =>
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX) || RuntimeInformation.IsOSPlatform(OSPlatform.Create("FREEBSD"))
                ? errno == 77 || errno == 78 || errno == 102 || errno == 45
                : errno == 37 || errno == 38 || errno == 95;
    }
}
