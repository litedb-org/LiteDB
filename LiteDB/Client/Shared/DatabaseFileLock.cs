using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Client.Shared
{
    /// <summary>Another opener holds an incompatible native admission lock.</summary>
    internal sealed class AdmissionConflictException : IOException
    {
        internal AdmissionConflictException(string message) : base(message) { }
        internal AdmissionConflictException(string message, int hresult) : base(message, hresult) { }
    }

    /// <summary>
    /// Handle-owned locks outside the database address space. OFD locks deliberately
    /// do not use POSIX process locks (closing ANY descriptor would release those),
    /// or flock (used by the runtime for FileStream sharing). Darwin's OFD and
    /// flock locks interact, so its byte ranges live on a separate persistent inode.
    /// </summary>
    internal sealed class DatabaseFileLock : IDisposable
    {
        internal const long Admission = long.MaxValue - 4096;
        internal const long Family = Admission + 1;
        internal const long ReadOnlyDirect = Admission + 2;
        // Keep legacy family and Phase 1 read-only marker offsets stable.
        // The mapped family must not publish a read-only Direct marker.
        internal const long MappedFamily = Admission + 3;
        // Windows only. Every admission passes this byte (shared, without waiting), and a holder that
        // converts its own shared admission to exclusive holds it exclusively: Windows cannot convert a
        // range lock in place, and no admission may start while the conversion has dropped Admission.
        internal const long Pending = Admission + 4;
        // Held (shared) by every Shared participant, never by a Direct opener. Read-only Direct
        // openers share Admission with each other and probe only this byte (D-24); a writable
        // Direct opener holds Admission exclusively, which already refuses them.
        internal const long SharedParticipant = Admission + 5;
        // Taken exclusively for a moment by a writable Shared admission's enforcement probe
        // (TrialRefused), which holds no exclusive byte of its own to test against.
        internal const long EnforcementProbe = Admission + 6;
        private SafeFileHandle _handle;
        private readonly SafeFileHandle _lockHandle;
        internal string Identity { get; private set; }
        /// <summary>
        /// Darwin's lock file name: the file identity; on macOS FAT and exFAT the directory's one lock file
        /// (<see cref="DatabaseLockFile.Folder"/>) for a database admission, and the hashed path
        /// (<see cref="DatabaseLockFile.PathKey"/>) for any other file (Shared coordination files).
        /// </summary>
        internal string LockKey { get; }
        /// <summary>
        /// D-33: a database admission on macOS FAT or exFAT (<c>msdos</c>, <c>exfat</c>), whose file IDs are not
        /// stable. Its locks are on the directory's lock file, shared by every database in the directory: one
        /// writer per folder. In this process it is keyed by <see cref="StoredPath"/>.
        /// </summary>
        internal bool FolderKeyed { get; }
        /// <summary>For <see cref="FolderKeyed"/>: the path as the volume stores it (realpath after the open).</summary>
        internal string StoredPath { get; }
        internal string Path { get; }
        internal bool ReadOnly { get; }
        /// <summary>The qualified volume; null when the caller skipped qualification.</summary>
        internal StorageVolume Volume { get; }

        // volume: the volume the caller already qualified (a created file's directory); otherwise qualify
        // classifies the opened file and refuses storage that is not native.
        // admission: the database file's own admission (NativeAdmission and its probes); on macOS FAT and exFAT it
        // takes the directory's lock file, and any other file (Shared coordination files) its hashed path.
        internal DatabaseFileLock(string filename, bool readOnly, bool create, string canonicalPath = null, bool qualify = true, bool readOnlyFallback = false,
            bool createLockFile = true, StorageVolume volume = null, bool admission = false)
        {
            _handle = DatabaseFileIdentity.Open(filename, readOnly, create);
            ReadOnly = readOnly;
            try
            {
                Identity = DatabaseFileIdentity.Read(_handle);
                Path = canonicalPath ?? DatabaseFileIdentity.CanonicalPath(filename);
                Volume = volume ?? (qualify ? DatabaseVolumePolicy.Qualify(_handle, Path) : null);
                // macOS FAT and exFAT IDs are not stable: an empty file has a provisional one, and on macOS 15 a
                // file with data can keep it for a while and change it while it is open. No lock file is named by it.
                var unstable = Darwin && DatabaseVolumePolicy.DarwinUnstableIdentity(_handle);
                FolderKeyed = unstable && admission;
                if (FolderKeyed) StoredPath = DatabaseFileIdentity.CanonicalPath(Path);
                // Coordination files are named after the database's one canonical path (DatabasePathLock refuses
                // a second spelling), and only the one Shared database of the directory has them.
                LockKey = FolderKeyed ? DatabaseLockFile.Folder : unstable ? DatabaseLockFile.PathKey(Path) : Identity;
                try { _lockHandle = Darwin ? this.OpenLockFile(readOnly, createLockFile) : _handle; }
                catch (Exception error) when (Darwin && readOnlyFallback &&
                    DatabaseLockFile.IsPermissionFailure(error) && DatabaseLockFile.IsImmutable(_handle))
                {
                    // With no writable data mode bits, or on a volume mounted read-only,
                    // the OS fences writers. The data-inode read lock preserves read-only access
                    // without creating state in an unwritable database directory.
                    _lockHandle = _handle;
                }
            }
            catch { _handle.Dispose(); throw; }
        }

        private SafeFileHandle OpenLockFile(bool readOnly, bool create)
        {
            // D-33: a read-only admission's description of the directory's lock file can later hold a writer of another
            // database of the directory (NativeAdmission.Join takes the write lock on it): open it for writing where
            // the directory allows it.
            if (FolderKeyed && readOnly)
            {
                try { return DatabaseLockFile.Open(Path, LockKey, false, create); }
                catch (Exception error) when (DatabaseLockFile.IsPermissionFailure(error)) { }
            }
            return DatabaseLockFile.Open(Path, LockKey, readOnly, create);
        }

        /// <summary>The identity of the open file now; <see cref="Identity"/> is the one it had when it was opened.</summary>
        internal string CurrentIdentity => DatabaseFileIdentity.Read(_handle, singleLink: false);

        /// <summary>D-33: this admission's database file is the one <paramref name="held"/> has open (<see cref="SameFile"/>).</summary>
        internal bool SameDatabase(DatabaseFileLock held) => SameFile(_handle, held._handle);

        /// <summary>
        /// D-33: this admission's lock file is the one <paramref name="held"/> has open and locked. The lock must also
        /// show through this description: two empty lock files, one of them deleted, could have one name and one ID.
        /// </summary>
        internal bool SameLockFile(DatabaseFileLock held) => SameFile(_lockHandle, held._lockHandle) && this.Conflicts(Admission);

        /// <summary>
        /// Whether two open descriptors on macOS FAT or exFAT are one file: one current path and one file ID. Neither is
        /// enough alone. A file that was deleted, or replaced by a rename, while open keeps its last path, so the file now
        /// at that path has the same one. An ID is not stable, but at one moment both descriptors of a file report the
        /// same one. Path and ID can change between the two reads (a rename, a first cluster): then they are read again.
        /// </summary>
        private static bool SameFile(SafeFileHandle opened, SafeFileHandle held)
        {
            for (var attempt = 0; ; attempt++)
            {
                var file = PathAndIdentity(opened);
                string other;
                try { other = PathAndIdentity(held); }
                catch (IOException) { return false; } // no path or no link any more: not a file just opened by its path
                if (file == other) return true;
                if (attempt == 4 || file == PathAndIdentity(opened)) return false;
            }
        }

        private static string PathAndIdentity(SafeFileHandle handle) => CurrentPath(handle) + "\0" + DatabaseFileIdentity.Read(handle);

        // The path of an open file as the volume stores it (Darwin F_GETPATH): after a rename while open, the new name;
        // after a delete or a replacement, the last one.
        private static string CurrentPath(SafeFileHandle handle)
        {
            var buffer = new byte[1024]; // MAXPATHLEN
            int result;
            do result = DatabaseUnixNative.Api.PathDarwin(handle, 50, buffer); // F_GETPATH
            while (result < 0 && Marshal.GetLastWin32Error() == 4);
            if (result < 0) throw Error("fcntl F_GETPATH");
            var length = Array.IndexOf(buffer, (byte)0);
            return System.Text.Encoding.UTF8.GetString(buffer, 0, length < 0 ? buffer.Length : length);
        }

        /// <summary>A read-only fallback that holds its locks on the data descriptor itself, not on a lock file.</summary>
        internal bool LocksDataFile => _lockHandle == _handle;

        /// <summary>
        /// The read-only fallback of macOS (<see cref="DatabaseLockFile.IsImmutable"/>): nobody can write the file, so
        /// every opener only reads and none excludes another. Its locks are on the data file, where macOS also shows the
        /// whole-file flock of every FileStream: a probe there would take another reader's stream for any lock.
        /// </summary>
        internal bool OnlyReaders => Darwin && LocksDataFile;

        /// <summary>
        /// D-33: a replacement installed at a <see cref="FolderKeyed"/> admission's path. The directory's lock file
        /// keeps every lock; only the data descriptor (and its identity) moves to the installed file.
        /// </summary>
        internal void AdoptData(DatabaseFileLock replacement)
        {
            // A read-only fallback holds its locks on the data descriptor itself: it keeps it (and is never rebuilt).
            if (_lockHandle == _handle)
            {
                replacement.Dispose();
                return;
            }
            var previous = _handle;
            _handle = replacement._handle;
            Identity = replacement.Identity;
            replacement._handle = previous;
            replacement.Dispose();
        }

        internal void Admit(bool shared)
        {
            var readOnlyDirect = ReadOnly && !shared;
            // Windows only: every admission passes Pending (shared, without waiting), which a
            // holder converting its own shared admission to exclusive holds exclusively.
            var pending = DatabaseFileIdentity.Windows;
            if (pending && !this.TryLock(Pending, exclusive: false))
                throw Busy("Another native admission is converting; retry opening.");
            try
            {
                // Read-only Direct openers coexist (D-24): each holds Admission shared, which a
                // writable Direct opener's exclusive lock refuses, and vice versa. Publish the
                // marker before probing for Shared participants. A racing Shared opener publishes
                // SharedParticipant before probing the marker: at least one refuses.
                if (readOnlyDirect) this.Mark(ReadOnlyDirect);
                this.Lock(Admission, exclusive: !shared && !readOnlyDirect);
            }
            finally { if (pending) this.Unlock(Pending); }
            if (readOnlyDirect)
            {
                if (this.Settled(SharedParticipant)) throw new AdmissionConflictException("A Shared participant holds the database.");
                return;
            }
            if (!shared) return;
            this.Mark(SharedParticipant);
            if (this.Settled(ReadOnlyDirect)) throw new AdmissionConflictException("A read-only Direct admission is active.");
        }

        // Windows has no lock query: Conflicts takes the range for a moment, so a concurrent
        // probe of the same byte (another opener's) can fail a marker lock or a probe briefly.
        // Only a holder that persists across a few attempts is a participant.
        private void Mark(long offset)
        {
            for (var attempt = 0; ; attempt++)
            {
                try { this.Lock(offset, exclusive: false); return; }
                catch (IOException error) when (DatabaseFileIdentity.Windows && attempt < 4 &&
                    error.HResult == unchecked((int)0x80070021)) { Thread.Sleep(1 + attempt); }
            }
        }

        private bool Settled(long offset)
        {
            for (var attempt = 0; ; attempt++)
            {
                if (!this.Conflicts(offset)) return false;
                if (!DatabaseFileIdentity.Windows || attempt == 4) return true;
                Thread.Sleep(1 + attempt);
            }
        }

        internal void Lock(long offset, bool exclusive)
        {
            SharedCoordinationDiagnostics.Operation();
            SharedCoordinationFile.Observe(this.Path, exclusive ? "mode-exclusive-lock" : "mode-shared-lock");
            if (DatabaseFileIdentity.Windows)
            {
                var position = Position(offset);
                if (!LockFileEx(_handle, exclusive ? 3u : 1u, 0, 1, 0, ref position))
                    throw Error("LockFileEx");
            }
            else this.UnixLock(offset, exclusive ? WriteLock : ReadLock, query: false);
        }

        internal void Unlock(long offset, long length = 1)
        {
            SharedCoordinationDiagnostics.Operation();
            if (DatabaseFileIdentity.Windows)
            {
                var position = Position(offset);
                if (!UnlockFileEx(_handle, 0, (uint)length, (uint)(length >> 32), ref position)) throw Error("UnlockFileEx");
            }
            else this.UnixLock(offset, UnlockLock, query: false, length: length);
        }

        internal void Downgrade(long offset)
        {
            // OFD conversion is atomic. Windows permits a shared lock over this
            // handle's exclusive lock; its first unlock then removes the exclusive
            // layer, leaving the shared lock continuously held.
            this.Lock(offset, exclusive: false);
            if (DatabaseFileIdentity.Windows) this.Unlock(offset);
        }

        // Only used for ranges this handle does not own, under the admission mutex.
        // F_OFD_GETLK works on read-only descriptors, unlike a trial write lock.
        internal bool Conflicts(long offset, long length = 1)
        {
            SharedCoordinationDiagnostics.Operation();
            if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (OnlyReaders) return false;
            if (!DatabaseFileIdentity.Windows && !EmulatesLockingProbe)
                return this.UnixLock(offset, WriteLock, query: true, length: length) != UnlockLock;
            if (!DatabaseFileIdentity.Windows)
            {
                // TESTING only: test by taking the range, as Windows must.
                if (this.UnixLock(offset, WriteLock, false, length, allowConflict: true) == -1) return true;
            }
            else
            {
                // Windows has no lock query: the probe holds a free range for a moment.
                var position = Position(offset);
                if (!LockFileEx(_handle, 3, 0, (uint)length, (uint)(length >> 32), ref position))
                {
                    if (Marshal.GetLastWin32Error() == 33) return true;
                    throw Error("LockFileEx probe");
                }
            }
            try { ProbeHolds(offset); }
            finally { this.Unlock(offset, length); }
            return false;
        }

#if DEBUG || TESTING
        /// <summary>Test hook: runs on the probing thread while a probe that takes the range holds it.</summary>
        [ThreadStatic] internal static Action<long> ProbeHeld;
        /// <summary>Test switch: on Linux and macOS, probe on this thread by taking the range, as on Windows.</summary>
        [ThreadStatic] internal static bool EmulateLockingProbe;
        private static bool EmulatesLockingProbe => EmulateLockingProbe;
#else
        private static bool EmulatesLockingProbe => false;
#endif

        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void ProbeHolds(long offset)
        {
#if DEBUG || TESTING
            if (ProbeHeld == null) return;
            LiteDB.Utils.Reachability.FaultPoint("ProbeHeld");
            ProbeHeld(offset);
#endif
        }

        /// <summary>
        /// Whether this admission is enforced against <paramref name="probe"/>, a fresh open file description
        /// of the same file: a non-blocking trial lock through it must be refused. F_OFD_GETLK alone can report a
        /// conflict on storage that still grants the lock (a lock-forwarding FUSE mount merges both owners).
        /// Windows probes by taking the range already (<see cref="Conflicts"/>). A read-only admission holds no
        /// exclusive byte and cannot take one, so it keeps the GETLK probe; a writer's own probe tests the storage.
        /// </summary>
        internal bool TrialRefused(DatabaseFileLock probe, bool exclusiveAdmission)
        {
#if DEBUG || TESTING
            if (DatabaseFileIdentity.IgnoredLocks?.Invoke(Path) == true) return false;
#endif
            if (DatabaseFileIdentity.Windows) return true;
            if (exclusiveAdmission) return !probe.TryLockOnce(Admission);
            if (ReadOnly) return true;
            // Another admission's probe holds the byte: the storage refused this one, which is enforcement.
            if (!this.TryLock(EnforcementProbe, exclusive: true)) return true;
            try { return !probe.TryLockOnce(EnforcementProbe); }
            finally { this.Unlock(EnforcementProbe); }
        }

        // A shared trial lock that is released again at once; false when it was refused.
        private bool TryLockOnce(long offset)
        {
            if (!this.TryLock(offset, exclusive: false)) return false;
            this.Unlock(offset);
            return true;
        }

        // Only documented lock conflicts mean busy. Other errors must propagate;
        // callers must never infer death from access, unsupported-kernel or I/O errors.
        internal bool TryLock(long offset, bool exclusive)
        {
            SharedCoordinationDiagnostics.Operation();
            if (!DatabaseFileIdentity.Windows)
                return this.UnixLock(offset, exclusive ? WriteLock : ReadLock, false, allowConflict: true) != -1;
            var position = Position(offset);
            if (LockFileEx(_handle, exclusive ? 3u : 1u, 0, 1, 0, ref position)) return true;
            if (Marshal.GetLastWin32Error() == 33) return false;
            throw Error("LockFileEx");
        }

        private static bool Darwin => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        private static short ReadLock => Darwin ? (short)1 : (short)0;
        private static short WriteLock => Darwin ? (short)3 : (short)1;
        private static short UnlockLock => 2;

        private short UnixLock(long offset, short type, bool query, long length = 1, bool allowConflict = false)
        {
            int result;
            short actual;
            do
            {
                if (Darwin)
                {
                    var value = new DarwinFlock { Start = offset, Length = length, Type = type };
                    result = DatabaseUnixNative.Api.LockDarwin(_lockHandle, query ? 92 : 90, ref value);
                    actual = value.Type;
                }
                else
                {
                    var value = new LinuxFlock { Start = offset, Length = length, Type = type };
                    result = DatabaseUnixNative.Api.LockLinux(_lockHandle, query ? 36 : 37, ref value);
                    actual = value.Type;
                }
            } while (result < 0 && Marshal.GetLastWin32Error() == 4 && !allowConflict); // EINTR
            if (result < 0)
            {
                var error = Marshal.GetLastWin32Error();
                // An interrupted nonblocking attempt acquired nothing. Return busy
                // so the caller's retry/deadline also bounds repeated EINTR.
                if (allowConflict && (error == 4 || error == 13 || error == (Darwin ? 35 : 11))) return -1;
                throw Error("fcntl OFD lock");
            }
            return actual;
        }

        internal static IOException Error(string operation)
        {
            var code = Marshal.GetLastWin32Error();
            // A refused non-blocking lock: EAGAIN/EACCES (Unix) or ERROR_LOCK_VIOLATION (Windows).
            if (operation == "LockFileEx" ? code == 33 : operation == "fcntl OFD lock" && (code == (Darwin ? 35 : 11) || code == 13))
                return new AdmissionConflictException(operation + " was refused (native error " + code + "): another opener holds an incompatible lock.",
                    DatabaseFileIdentity.Windows ? unchecked((int)0x80070000) | code : unchecked((int)0x80131620));
            var error = new IOException(operation + " failed (native error " + code + "). " +
                "Database admission requires working OS locks on a supported local filesystem.",
                DatabaseFileIdentity.Windows ? unchecked((int)0x80070000) | code : unchecked((int)0x80131620));
            error.Data[SharedLockFile.ErrnoKey] = code;
            return error;
        }

        /// <summary>A lock call the file system does not support: ENOLCK, EINVAL, ENOSYS, EOPNOTSUPP/ENOTSUP
        /// (Windows: ERROR_NOT_SUPPORTED, ERROR_INVALID_FUNCTION).</summary>
        internal static bool LocksUnsupported(IOException error)
        {
            if (!(error.Data[SharedLockFile.ErrnoKey] is int code) || error is AdmissionConflictException) return false;
            if (DatabaseFileIdentity.Windows) return code == 50 || code == 1;
            // ENOLCK, ENOSYS, EOPNOTSUPP/ENOTSUP. Not EINVAL: it also means a kernel without OFD locks or a bad call.
            return Darwin ? code == 77 || code == 78 || code == 45 || code == 102
                : code == 37 || code == 38 || code == 95;
        }

        // A lock conflict, with the HResult a refused native lock has on this platform.
        internal static IOException Busy(string message) =>
            new AdmissionConflictException(message, DatabaseFileIdentity.Windows ? unchecked((int)0x80070021) : unchecked((int)0x80131620));

        public void Dispose()
        {
            try
            {
                // A process forked from this one shares our open file descriptions,
                // and an OFD lock lasts until every copy is closed. Unlock first so
                // a child that has not exec'd (or never will) keeps none of ours.
                if (!DatabaseFileIdentity.Windows && _lockHandle != null && !_lockHandle.IsClosed)
                    this.UnixLock(0, UnlockLock, query: false, length: 0);
            }
            catch (IOException) { /* Closing still releases this process's copy. */ }
            finally
            {
                if (_lockHandle != _handle) _lockHandle?.Dispose();
                _handle.Dispose();
            }
        }

        // struct flock64 of the kernel's include/uapi/asm-generic/fcntl.h (short l_type, short l_whence,
        // __kernel_loff_t l_start, l_len, __kernel_pid_t l_pid), which glibc's struct flock64 and musl's
        // struct flock (always 64-bit off_t) repeat. x86-64, arm64 and 32-bit ARM EABI all align long long
        // to 8: l_start 8, l_len 16, l_pid 24, sizeof 32. Explicit offsets keep that layout on a 32-bit
        // runtime too; i386 aligns long long to 4 and is not a supported ABI.
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        internal struct LinuxFlock
        {
            [FieldOffset(0)] internal short Type;
            [FieldOffset(2)] internal short Whence;
            [FieldOffset(8)] internal long Start;
            [FieldOffset(16)] internal long Length;
            [FieldOffset(24)] internal int Pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DarwinFlock
        {
            internal long Start, Length;
            internal int Pid;
            internal short Type, Whence;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Overlapped
        {
            internal IntPtr Internal, InternalHigh;
            internal uint Offset, OffsetHigh;
            internal IntPtr Event;
        }

        private static Overlapped Position(long offset) => new Overlapped
            { Offset = (uint)offset, OffsetHigh = (uint)(offset >> 32) };

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LockFileEx(SafeFileHandle handle, uint flags, uint reserved,
            uint length, uint lengthHigh, ref Overlapped position);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnlockFileEx(SafeFileHandle handle, uint reserved,
            uint length, uint lengthHigh, ref Overlapped position);
    }
}
