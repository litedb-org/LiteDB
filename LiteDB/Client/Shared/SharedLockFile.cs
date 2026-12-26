using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// The cross-process half of the database mutex on Unix: an exclusive flock on
    /// <c>&lt;database&gt;-lock</c>, taken after the named mutex and released before it.
    /// A .NET named mutex on Unix is only one object among processes that share the
    /// runtime's backing directory. .NET 8.0.32, 9.0.21, 10.0.13 and 11 scope that
    /// directory per user by default, and containers with a private /tmp never share it,
    /// so two such processes get two mutexes with the same name and could write at
    /// once. A flock belongs to the file itself, so it excludes every process that opens
    /// the same inode, whatever its account, runtime patch or mount namespace. Within one
    /// mutex domain the lock is always free when the named mutex is acquired (holders
    /// drop it before the mutex), so it adds two system calls and no waiting.
    /// </summary>
    internal sealed class SharedLockFile
    {
        private const int LOCK_EX = 2;
        private const int LOCK_NB = 4;
        private const int LOCK_UN = 8;
        private const int ENOENT = 2;
        private const int EINTR = 4;
        private const int EBADF = 9;
        private const int EROFS = 30; // Linux and macOS
        private const int O_RDONLY = 0;
        private const int O_RDWR = 2;
        private const int AccessDenied = 13; // EACCES
        private static readonly TimeSpan MaxPoll = TimeSpan.FromMilliseconds(20);

        private readonly object _sync = new object();
        private readonly string _path;
        private readonly Action<string> _create;
        private readonly string _requirement;
        private readonly bool _strict;
        private int _descriptor = -1;
        private int _holds;
#if DEBUG || TESTING
        /// <summary>Observer: a blocking acquisition found the lock held by another mutex domain (path).</summary>
        internal static Action<string> Contended;
#endif

        /// <param name="path">The lock file, <see cref="PathFor"/> of the database.</param>
        /// <param name="create">Creates a missing file; tests replace it to model a concurrent creator.</param>
        /// <param name="requirement">Explains the lock in failures; null: the Shared database mutex.</param>
        /// <param name="strict">Refuse a symlink, a non-regular file or a hard-linked file at the name, as the
        /// admission lock files do (the path fence's lock file in <c>.litedb-admission</c>).</param>
        internal SharedLockFile(string path, Action<string> create = null, string requirement = null, bool strict = false)
        {
            _path = path;
            _create = create ?? CreateFile;
            _requirement = requirement;
            _strict = strict;
        }

        /// <summary>Exception data key holding the errno of a failed open or flock.</summary>
        internal const string ErrnoKey = "LiteDB.SharedLockFile.Errno";

        internal string Path => _path;

        /// <summary>True while this instance holds the lock (test observation).</summary>
        internal bool IsHeld
        {
            get { using (UninterruptedLock.Enter(_sync)) return _holds > 0; }
        }

        internal static string PathFor(string filename) => filename + "-lock";

        /// <summary>
        /// The lock for a file-backed Shared database on Unix; null on Windows, where the
        /// named mutex is machine-wide, and for memory, temp or caller-provided streams.
        /// </summary>
        internal static SharedLockFile For(string filename, bool customStreams)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return null;
            if (customStreams || string.IsNullOrEmpty(filename) || filename == ":memory:" || filename == ":temp:") return null;
            return new SharedLockFile(PathFor(filename));
        }

        /// <summary>
        /// Take the lock while the caller owns the named mutex. Blocking waits for a holder
        /// in another mutex domain; otherwise returns false when one holds it.
        /// </summary>
        internal bool Enter(bool block) => this.Enter(block ? Timeout.InfiniteTimeSpan : TimeSpan.Zero);

        /// <summary>
        /// Take the lock while the caller owns the named mutex, waiting at most
        /// <paramref name="timeout"/> (<see cref="Timeout.InfiniteTimeSpan"/>: no limit) for a holder in
        /// another mutex domain. False when that holder kept it; the caller then gives the mutex back.
        /// </summary>
        internal bool Enter(TimeSpan timeout)
        {
            using (UninterruptedLock.Enter(_sync))
            {
                // A recursion of the named mutex by the same owner keeps the lock.
                if (_holds > 0) { _holds++; return true; }
            }

            Bind(out var open, out var flock, out var close);
            var descriptor = this.OpenDescriptor(open, O_RDONLY);
            var writable = false;
            var wait = TimeSpan.FromMilliseconds(1);
            var waited = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                while (true)
                {
                    if (flock(descriptor, LOCK_EX | LOCK_NB) == 0) break;
                    var errno = Marshal.GetLastWin32Error();
                    if (errno == EINTR) continue;
                    if (errno == EBADF && !writable && !_strict)
                    {
                        // Linux NFS makes flock a byte-range lock of the server: an exclusive one needs a descriptor
                        // open for writing. (The path fence does without a lock there, NativeAdmission.EnterPathLock.)
                        var reopened = this.OpenDescriptor(open, O_RDWR);
                        close(descriptor);
                        descriptor = reopened;
                        writable = true;
                        continue;
                    }
                    if (errno != WouldBlock) throw this.Failure("flock", errno);
                    var left = timeout == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : timeout - waited.Elapsed;
                    if (left <= TimeSpan.Zero)
                    {
                        close(descriptor);
                        return false;
                    }
#if DEBUG || TESTING
                    if (wait.Ticks == TimeSpan.TicksPerMillisecond) Volatile.Read(ref Contended)?.Invoke(_path);
#endif
                    Thread.Sleep(wait < left ? wait : left);
                    if (wait < MaxPoll) wait = TimeSpan.FromTicks(wait.Ticks * 2);
                }
            }
            catch
            {
                close(descriptor);
                throw;
            }

            using (UninterruptedLock.Enter(_sync))
            {
                _descriptor = descriptor;
                _holds = 1;
            }
            return true;
        }

        /// <summary>Drop one hold; the last one unlocks and closes before the named mutex is released.</summary>
        internal void Exit()
        {
            int descriptor;
            using (UninterruptedLock.Enter(_sync))
            {
                if (_holds == 0) return;
                if (--_holds > 0) return;
                descriptor = _descriptor;
                _descriptor = -1;
            }
            Bind(out _, out var flock, out var close);
            // Closing the only descriptor of this open file releases the lock as well.
            flock(descriptor, LOCK_UN);
            close(descriptor);
        }

        private int OpenDescriptor(NativeLibc.OpenCall open, int access)
        {
            bool created = false, awaited = false;
            while (true)
            {
                var descriptor = open(_path, _strict ? AdmissionDirectory.ReadOnlyFlags : access | CloseOnExec);
                if (descriptor >= 0) return _strict ? this.RequirePlainFile(descriptor) : descriptor;
                var errno = Marshal.GetLastWin32Error();
                if (errno == EINTR) continue;
                if (_strict && errno == (_darwin ? 62 : 40))
                    throw new IOException(this.Requirement() + " The lock file must not be a symbolic link.");
                if (errno == AccessDenied && !awaited)
                {
                    awaited = true;
                    DatabaseFileRights.AwaitRights(_path);
                    continue;
                }
                if (errno != ENOENT || created) throw this.Failure(access == O_RDWR ? "open for writing, which flock needs here (NFS)," : "open", errno);
                this.Create();
                created = true;
            }
        }

        private int RequirePlainFile(int descriptor)
        {
            using var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)descriptor, ownsHandle: false);
            string problem = null;
            try
            {
                if ((AdmissionDirectory.Mode(handle) & 0xf000) != 0x8000) problem = "a regular file";
                else if (AdmissionDirectory.Links(handle) != 1) problem = "a file with a single link";
            }
            catch (IOException error) { problem = "inspectable (" + error.Message + ")"; }
            if (problem == null) return descriptor;
            Bind(out _, out _, out var close);
            close(descriptor);
            throw new IOException(this.Requirement() + " The lock file must be " + problem + ".");
        }

        // Read access suffices for flock (except on NFS), so another account can share a 0644 file.
        // Never deleted: a replaced inode would split the participants.
        private void Create()
        {
            try
            {
                _create(_path);
            }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && File.Exists(_path))
            {
                // A concurrent creator won: its lock may refuse our shared open (IOException), or
                // fs.protected_regular may refuse O_CREAT on its file in a sticky world-writable
                // directory (access denied). The caller reopens the existing file without O_CREAT,
                // which needs read access only and still refuses an unreadable file.
            }
            catch (UnauthorizedAccessException ex)
            {
                // Typically a read-only participant in a directory it cannot write. Without the lock
                // it could read beside a writer of another mutex domain, so it is refused; an existing
                // file needs read access only.
                throw this.CannotCreate("The directory '" + System.IO.Path.GetDirectoryName(_path) + "' is not writable",
                    "or grant create rights in that directory" + (_strict
                        ? " to every account that shares the database, as the database directory does" : ""), ex);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) == EROFS)
            {
                // A read-only mount: .NET raises EROFS as an IOException whose HResult is the errno.
                // Refused for the same reason; no right granted to the account can create the file.
                throw this.CannotCreate("The file system holding '" + this.Database() + "' is a read-only file system",
                    "before mounting it read-only, or mount it writable", ex);
            }
            catch (IOException ex)
            {
                throw new IOException(this.Requirement() + " It could not be created: " + ex.Message, ex);
            }
        }

        private string Database() =>
            _path.EndsWith("-lock", StringComparison.Ordinal) ? _path.Substring(0, _path.Length - 5) :
            System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(_path));

        private IOException CannotCreate(string reason, string remedy, Exception ex) =>
            new IOException(reason + " and '" + _path + "' does not exist. Pre-create '" + _path +
                "' as an empty file readable by every account that shares the database (an existing lock file needs read access only), " +
                remedy + ". " + this.Requirement() + " It could not be created: " + ex.Message, ex);

        private static void CreateFile(string path)
        {
            DatabaseFileRights.Create(path, path.Substring(0, path.Length - "-lock".Length));
            using (new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
        }

        private IOException Failure(string call, int errno)
        {
            var error = new IOException(this.Requirement() + " " + call + " failed with errno " + errno + "." + (errno == AccessDenied ? " " + this.Advice() : ""));
            error.Data[ErrnoKey] = errno;
            return error;
        }

        // Also after a process that was killed before it gave the file that it had created its rights.
        private string Advice() => _strict
            ? "Every account needs read access to this file, and in its directory '" + System.IO.Path.GetDirectoryName(_path) + "' the same rights as in the database directory. Correct them with chmod."
            : DatabaseFileRights.Advice(this.Database());

        private string Requirement() =>
            (_requirement ?? "Shared mode on Unix excludes other processes") + " with an exclusive flock on '" + _path +
            "': the first process must be able to create it, every process must be able to read it, and the file system must support flock.";

        private static void Bind(out NativeLibc.OpenCall open, out NativeLibc.FlockCall flock, out NativeLibc.CloseCall close)
        {
            if (!NativeLibc.TryGetFileLock(out open, out flock, out close))
                throw new PlatformNotSupportedException("Shared mode on Unix needs flock from the C library, which could not be loaded.");
        }

        private static readonly bool _darwin = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        private static readonly bool _bsd =
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX) || RuntimeInformation.IsOSPlatform(OSPlatform.Create("FREEBSD"));

        // EWOULDBLOCK (= EAGAIN) and O_CLOEXEC differ between Linux and the BSDs.
        private static int WouldBlock => _bsd ? 35 : 11;

        private static int CloseOnExec =>
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? 0x1000000 : _bsd ? 0x100000 : 0x80000;
    }
}
