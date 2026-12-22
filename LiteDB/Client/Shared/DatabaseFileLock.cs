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
        private readonly SafeFileHandle _handle;
        private readonly SafeFileHandle _lockHandle;
        internal string Identity { get; private set; }
        /// <summary>
        /// Darwin's lock file name: the file identity, or on macOS FAT and exFAT, for a file that is not a database
        /// admission (coordination files), its path (<see cref="DatabaseLockFile.PathKey"/>).
        /// </summary>
        internal string LockKey { get; private set; }
        /// <summary>
        /// A database admission on macOS FAT or exFAT that found the database empty: it is keyed by the provisional
        /// file ID and holds the directory's creation gate until <see cref="Settle"/> moves it to the real one.
        /// </summary>
        internal bool Provisional { get; private set; }
        internal string Path { get; }
        internal bool ReadOnly { get; }
        /// <summary>The qualified volume; null when the caller skipped qualification.</summary>
        internal StorageVolume Volume { get; }

        // volume: the volume the caller already qualified (a created file's directory); otherwise qualify
        // classifies the opened file and refuses storage that is not native.
        // admission: the database file's own admission (NativeAdmission and its probes), keyed by the file ID on every
        // volume; any other file (Shared coordination files) is keyed by its path on macOS FAT and exFAT.
        internal DatabaseFileLock(string filename, bool readOnly, bool create, string canonicalPath = null, bool qualify = true, bool readOnlyFallback = false,
            bool createLockFile = true, StorageVolume volume = null, bool admission = false)
        {
            _handle = DatabaseFileIdentity.Open(filename, readOnly, create);
            ReadOnly = readOnly;
            IDisposable gate = null;
            try
            {
                Identity = DatabaseFileIdentity.Read(_handle);
                Path = canonicalPath ?? DatabaseFileIdentity.CanonicalPath(filename);
                Volume = volume ?? (qualify ? DatabaseVolumePolicy.Qualify(_handle, Path) : null);
                var unstable = Darwin && DatabaseVolumePolicy.DarwinUnstableIdentity(_handle);
                if (unstable && admission)
                {
                    gate = this.EnterCreationGate(readOnly);
                    Identity = DatabaseFileIdentity.Read(_handle); // ordered by the gate
                }
                // Coordination files are named after the database's one canonical path (DatabasePathLock refuses
                // a second spelling), and a coordination file can get its first cluster while it is held.
                LockKey = unstable && !admission ? DatabaseLockFile.PathKey(Path) : Identity;
                try { _lockHandle = Darwin ? DatabaseLockFile.Open(Path, LockKey, readOnly, createLockFile) : _handle; }
                catch (Exception error) when (Darwin && readOnlyFallback &&
                    DatabaseLockFile.IsPermissionFailure(error) && DatabaseLockFile.IsImmutable(_handle))
                {
                    // With no writable data mode bits, stable OS permissions fence
                    // writers. The data-inode read lock preserves read-only access
                    // without creating state in an unwritable database directory.
                    _lockHandle = _handle;
                }
            }
            catch
            {
                if (Provisional) DatabaseCreationGate.ExitExclusive(Path);
                _handle.Dispose();
                throw;
            }
            finally { gate?.Dispose(); }
        }

        /// <summary>
        /// D-32(b): before a database admission on macOS FAT or exFAT reads the file ID. A database with data holds
        /// the directory's creation gate shared until its lock file is open (returned). An empty one is being
        /// created: a writable admission holds the gate exclusively and stays <see cref="Provisional"/>; a read-only
        /// one is refused, as the engine refuses to open an empty database read-only.
        /// </summary>
        private IDisposable EnterCreationGate(bool readOnly)
        {
            if (Length(_handle) > 0) return DatabaseCreationGate.EnterShared(Path, readOnly);
            if (readOnly)
            {
                // A probe of this process's own creation (NativeAdmission.Gate orders it) keys the provisional ID.
                if (DatabaseCreationGate.HeldHere(Path)) return null;
                throw Busy("The database is being created by another process; retry opening.");
            }
            DatabaseCreationGate.EnterExclusive(Path);
            Provisional = true;
            // Another creator may have given it data while this one waited.
            if (Length(_handle) > 0) this.ReleaseCreation();
            return null;
        }

        /// <summary>
        /// Moves a <see cref="Provisional"/> admission to the real file ID once the database has data: its lock file
        /// is renamed (atomically, with every lock on it) to the name an opener of the database now derives, and the
        /// creation gate is released. False while the database is still empty. Called with NativeAdmission.Gate held.
        /// </summary>
        internal bool Settle()
        {
            if (!Provisional) return true;
            if (Length(_handle) == 0) return false;
            var identity = DatabaseFileIdentity.Read(_handle);
            if (identity != LockKey && _lockHandle != _handle) DatabaseLockFile.Rename(Path, LockKey, identity);
            Identity = LockKey = identity;
            this.ReleaseCreation();
            return true;
        }

        private void ReleaseCreation()
        {
            Provisional = false;
            DatabaseCreationGate.ExitExclusive(Path);
        }

        private static long Length(SafeFileHandle handle)
        {
            var stat = new byte[256];
            if (DatabaseUnixNative.Stat(handle, stat) != 0) throw Error("Database fstat");
            return DatabaseUnixNative.StatSize(stat);
        }

        /// <summary>A whole-file OFD lock on a lock file of its own (the creation gate), without waiting.</summary>
        internal static bool TryLockWhole(SafeFileHandle handle, bool exclusive)
        {
            var value = new DarwinFlock { Start = 0, Length = 0, Type = exclusive ? WriteLock : ReadLock };
            int result;
            do result = DatabaseUnixNative.Api.LockDarwin(handle, 90, ref value);
            while (result < 0 && Marshal.GetLastWin32Error() == 4);
            if (result == 0) return true;
            if (Marshal.GetLastWin32Error() == 35) return false; // EAGAIN
            throw Error("fcntl OFD lock");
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
                // A creator that closes before its database has data leaves it empty: the next writable admission
                // creates it again.
                if (Provisional) this.ReleaseCreation();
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
