using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using LiteDB.Utils;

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
        /// Fences one canonical path: database creation, Direct maintenance, rebuild replacement and mapped
        /// recovery. On Windows a named mutex, which is machine-wide. On Unix <see cref="PathGate"/> orders this
        /// process's threads and an exclusive flock on <see cref="PathLockFilename"/>, taken after it and dropped
        /// before it, orders processes, whatever their runtime, account or mutex store. No named mutex there:
        /// .NET keeps those below XDG_RUNTIME_DIR or the user's home, and a Direct connection must also work
        /// for an account that has neither (a container with a numeric user or a read-only root file system).
        /// </summary>
        internal sealed class PathFence : IDisposable
        {
            private readonly Mutex _mutex;
            private readonly PathGate _gate;
            private readonly SharedLockFile _file;

            /// <param name="lockFile">False: order this process alone and leave the lock file untouched
            /// (see <see cref="EnterOpenPath"/>).</param>
            /// <param name="wait">How long to wait for the fence; <see cref="PathTimeout"/> when not given.</param>
            internal PathFence(string canonical, bool readOnly, bool lockFile = true, TimeSpan? wait = null)
            {
                var timeout = wait ?? PathTimeout;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    FencesCreation = true;
                    _mutex = SharedMutexFactory.Create("LiteDB.Admission.Path." + SharedMutexNameFactory.CreateUsingSha1(canonical));
                    try { if (!SharedNamedMutexWait.WaitOne(_mutex, timeout)) throw PathBusy(); }
                    catch (AbandonedMutexException) { }
                    catch { _mutex.Dispose(); throw; }
                    return;
                }
                FencesCreation = lockFile;
                var waited = Stopwatch.StartNew();
                _gate = PathGate.Enter(PathLockFilename(canonical), timeout);
                try { if (lockFile) _file = EnterPathLock(_gate, canonical, timeout - waited.Elapsed, readOnly); }
                catch { _gate.Exit(); throw; }
            }

            /// <summary>False when the cross-process half was skipped on Unix: the holder must not create
            /// the database (or anything else) at this path.</summary>
            internal bool FencesCreation { get; }

            public void Dispose()
            {
                if (_mutex != null)
                {
                    try { _mutex.ReleaseMutex(); } finally { _mutex.Dispose(); }
                    return;
                }
                try
                {
                    _file?.Exit();
                    if (_file?.IsHeld == false) _gate.File = null;
                }
                finally { _gate.Exit(); }
            }
        }

        /// <summary>
        /// The threads of this process at one path on Unix. Recursive, because maintenance enters the fence again
        /// (Maintain -> Rebuild -> LockReplacement), and owned by a thread, like the named mutex on Windows.
        /// </summary>
        private sealed class PathGate
        {
            private static readonly Dictionary<string, PathGate> Gates = new Dictionary<string, PathGate>(StringComparer.Ordinal);
            private readonly string _path;
            private int _users;

            private PathGate(string path) => _path = path;

            /// <summary>The lock file this gate's owner holds, for its nested entries: the flock of a second
            /// descriptor would conflict with the owner's own. Only the owner reads or writes it.</summary>
            internal SharedLockFile File;

            internal static PathGate Enter(string path, TimeSpan timeout)
            {
                PathGate gate;
                lock (Gates)
                {
                    if (!Gates.TryGetValue(path, out gate)) Gates[path] = gate = new PathGate(path);
                    gate._users++;
                }
                var entered = false;
                try { Monitor.TryEnter(gate, timeout, ref entered); }
                finally { if (!entered) gate.Leave(); }
                return entered ? gate : throw PathBusy();
            }

            internal void Exit()
            {
                Monitor.Exit(this);
                this.Leave();
            }

            private void Leave()
            {
                using (UninterruptedLock.Enter(Gates)) if (--_users == 0) Gates.Remove(_path);
            }
        }

        /// <param name="readOnly">A read-only open, which creates and replaces nothing: where the path lock
        /// file cannot be created (no create right, read-only file system) it orders this process alone.</param>
        internal static IDisposable EnterPath(string filename, bool readOnly = false) =>
            new PathFence(DatabaseFileIdentity.CanonicalPath(filename), readOnly);

        /// <summary>
        /// The path fence of an ordinary Shared open, which creates nothing unless the database is missing.
        /// It takes the lock file only where it already exists (creation, maintenance or replacement made it
        /// for this directory) or where this open will create the database. Otherwise it orders this process
        /// alone, so a refused or read-only open of an existing database leaves no new file, as before the
        /// lock file existed. Such an open cannot create the database: <see cref="PathFence.FencesCreation"/>
        /// is false, and a database that disappears under it (a replacement in progress in another process,
        /// which holds the lock file) is refused as busy instead of being created afresh. Every operation that
        /// replaces files takes the lock file itself, and its native admission on both inodes refuses this
        /// open's admission while it runs.
        /// </summary>
        internal static PathFence EnterOpenPath(string filename, bool readOnly, bool create)
        {
            var canonical = DatabaseFileIdentity.CanonicalPath(filename);
            var lockFile = System.IO.File.Exists(PathLockFilename(canonical)) || (!readOnly && create && !System.IO.File.Exists(canonical));
            return new PathFence(canonical, readOnly, lockFile);
        }

        /// <summary>
        /// The path fence for a look at a rebuild's guard: it creates nothing. The native registry gate comes after
        /// the fence in the lock order, so a caller inside it does not wait: a rebuild that runs is busy at once.
        /// Null on a platform without the fence.
        /// </summary>
        internal static IDisposable EnterPathOfRebuild(string canonical) => !DatabaseFileIdentity.SupportedFor(canonical) ? null :
            new PathFence(canonical, readOnly: true, lockFile: System.IO.File.Exists(PathLockFilename(canonical)),
                wait: Monitor.IsEntered(Gate) ? TimeSpan.Zero : PathTimeout);

        private const string BusyKey = "LiteDB.NativeAdmission.PathBusy";

        internal static IOException PathBusy()
        {
            var busy = new IOException("Database admission is busy; retry opening.");
            busy.Data[BusyKey] = true;
            return busy;
        }

        // Null (this process alone is ordered) where the lock file cannot serve:
        // - no flock on the file system: such storage also has no native admission (D-23);
        // - the database directory is not writable by this process, or is read-only: it can neither create
        //   nor rename a file there, so all it does under the fence is an explicit checkpoint, and it holds the
        //   database's native admission for that. A process that may replace the file needs that admission too;
        //   a read-only open also when only the lock file cannot be made: it creates and replaces nothing;
        // - any other failure on storage that cannot hold native admission (network, virtual, unknown): an
        //   open there is refused, or opted in (D-23), and then nothing orders processes, as in 5.0.21.
        // A holder in another process is never a fallback: it refuses as busy.
        private static SharedLockFile EnterPathLock(PathGate gate, string canonical, TimeSpan timeout, bool readOnly)
        {
            if (gate.File != null)
            {
                gate.File.Enter(TimeSpan.Zero);
                return gate.File;
            }
            var path = PathLockFilename(canonical);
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
                return gate.File = file;
            }
            catch (Exception error) when (!(error.Data[BusyKey] is bool) && !(error is ThreadInterruptedException) && OnUnqualifiedStorage(canonical))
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
