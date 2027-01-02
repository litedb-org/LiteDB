using System;
using System.IO;
using System.Diagnostics;
using System.Threading;

namespace LiteDB.Client.Shared
{
    // One file, three independently OPENED descriptions. Never dup an owner to
    // probe it: OFD_GETLK deliberately ignores locks on its own description.
    internal sealed class SharedRangeLocks : IDisposable
    {
        private readonly DatabaseFileLock _owner;
        private readonly DatabaseFileLock _probe;
        private readonly DatabaseFileLock _writer;
        private bool _writing, _sharedDms;
#if DEBUG || TESTING
        [ThreadStatic] internal static Action WriteRetry;
        /// <summary>Test hook: a claimer that owns a slot waits for its liveness byte (argument: slot).</summary>
        [ThreadStatic] internal static Action<int> LivenessWait;
#endif
#if DEBUG || TESTING
        internal long WriteAcquisitions { get; private set; }
#endif
        internal string Identity => _owner.Identity;

        /// <param name="path">The coordination file.</param>
        /// <param name="database">The data file, whose rights a new coordination file gets.</param>
        internal SharedRangeLocks(string path, string database = null)
        {
            try
            {
                if (database != null) DatabaseFileRights.Create(path, database);
                _owner = new DatabaseFileLock(path, false, true);
                _probe = new DatabaseFileLock(path, false, false);
                _writer = new DatabaseFileLock(path, false, false);
                if (_owner.Identity != _probe.Identity || _owner.Identity != _writer.Identity ||
                    DatabaseFileIdentity.CanonicalPath(path) != Path.GetFullPath(path))
                    throw new IOException("Shared coordination pathname changed or is an alias.");
            }
            catch (UnauthorizedAccessException error) when (database != null)
            {
                this.Dispose();
                throw new UnauthorizedAccessException(error.Message + ". " + DatabaseFileRights.Advice(database), error);
            }
            catch { this.Dispose(); throw; }
        }

        internal bool ExclusiveDms { get; private set; }
        internal bool TryExclusiveDms()
        {
            if (ExclusiveDms) return true;
            // Every production conversion owns bootstrap. Windows cannot upgrade
            // a shared LockFileEx range in place: drop only our shared layer while
            // bootstrap excludes new attach/reset/recovery, then restore it on
            // contention or error. Existing peers keep their shared locks.
            var restore = _sharedDms && DatabaseFileIdentity.Windows;
            if (restore) _owner.Unlock(SharedMemoryLayout.Dms);
            var acquired = false;
            try
            {
                acquired = _owner.TryLock(SharedMemoryLayout.Dms, true);
                if (!acquired) return false;
                _sharedDms = false;
                ExclusiveDms = true;
                return true;
            }
            finally { if (restore && !acquired) _owner.Lock(SharedMemoryLayout.Dms, false); }
        }
        internal bool TryShareDms()
        {
            if (!_owner.TryLock(SharedMemoryLayout.Dms, false)) return false;
            ExclusiveDms = false;
            _sharedDms = true;
            return true;
        }
        /// <summary>
        /// Exclusive DMS of a file that nobody uses (true: the first participant), or shared DMS of one that
        /// is ready (false). Nothing is held while waiting: two openers that both kept shared DMS of a file
        /// that is not ready would each wait for the other one's to go. Processes with their named mutexes in
        /// different stores (accounts, containers) meet here, because the bootstrap mutex does not separate them.
        /// </summary>
        /// <param name="wait">Called between two attempts, with whether the file was there but not ready.</param>
        internal bool EnterDms(Func<bool> ready, Action<bool> wait)
        {
            while (true)
            {
                var shared = this.TryShareDms();
                if (shared)
                {
                    if (ready()) return false;
                    _owner.Unlock(SharedMemoryLayout.Dms);
                    _sharedDms = false;
                }
                wait(shared);
                if (this.TryExclusiveDms()) return true;
            }
        }
        internal void DowngradeDms() { _owner.Downgrade(SharedMemoryLayout.Dms); ExclusiveDms = false; _sharedDms = true; }
        /// <summary>
        /// The whole claim's budget for liveness bytes still held after their claim byte was taken
        /// (one deadline across all slots, see <see cref="SharedMemoryAuthority"/>'s Claim). A probe
        /// holds one for microseconds; a dead owner's lock on Windows is released asynchronously,
        /// measured at most 43 ms over ~10,000 kills on hosted runners. 500 ms is ten times that
        /// and far below what other openers wait for the bootstrap mutex this claim holds.
        /// </summary>
#if DEBUG || TESTING
        internal static TimeSpan ClaimWait = TimeSpan.FromMilliseconds(500);
#else
        internal static readonly TimeSpan ClaimWait = TimeSpan.FromMilliseconds(500);
#endif

        internal bool TryClaim(int slot) => this.TryClaim(slot, ClaimWait);

        /// <summary>
        /// Claim a slot: its claim byte, then its liveness byte, both held for the owner's life. A
        /// held claim byte means an owner (live or still being released after death): skip at once.
        /// Once the claim byte is ours no live owner can hold the liveness byte, so whoever holds it
        /// lets go soon: a probe testing it (Windows takes the byte to test it) or the lock of an
        /// owner that died and whose release is still in progress. Wait up to
        /// <paramref name="wait"/> for it (at least one try); then give the claim byte back and
        /// treat the slot as owned.
        /// </summary>
        internal bool TryClaim(int slot, TimeSpan wait)
        {
            if (!_owner.TryLock(Slot(slot), true)) return false;
            var waited = Stopwatch.StartNew();
            var notified = false;
            while (!_owner.TryLock(Liveness(slot), true))
            {
#if DEBUG || TESTING
                if (!notified) LivenessWait?.Invoke(slot);
#endif
                notified = true;
                if (waited.Elapsed >= wait)
                {
                    LiteDB.Utils.Reachability.Sometimes("maintenance:shared-slot-liveness-busy");
                    _owner.Unlock(Slot(slot));
                    return false;
                }
                Thread.Sleep(1);
            }
            return true;
        }

        internal void ReleaseSlot(int slot)
        {
            _owner.Unlock(Liveness(slot));
            _owner.Unlock(Slot(slot));
        }

        /// <summary>Whether the slot has a live owner: tests only its liveness byte, never the claim byte.</summary>
        internal bool IsLive(int slot) => _probe.Conflicts(Liveness(slot));

        internal void EnterWrite() => this.EnterWrite(false);

        /// <param name="wait">Wait for the lock of an owner that was killed. Always for a writer: whoever met its
        /// abandoned mutex can have been a reader, which does not come here.</param>
        internal void EnterWrite(bool wait)
        {
            if (_writing) throw new InvalidOperationException("WRITE is already owned.");
            if (!_writer.TryLock(SharedMemoryLayout.Write, true))
            {
#if DEBUG || TESTING
                LiteDB.Utils.Reachability.FaultPoint("WriteRetry");
                WriteRetry?.Invoke();
#endif
                // A killed process can abandon its named mutex before the kernel
                // finishes closing its OFD descriptions. Keep main ownership and
                // require the actual WRITE lock; never infer its release from death.
                if (!wait || !System.Threading.SpinWait.SpinUntil(
                    () => _writer.TryLock(SharedMemoryLayout.Write, true), TimeSpan.FromSeconds(5)))
                    throw new IOException("Shared main mutex / WRITE ownership mismatch.");
            }
            _writing = true;
#if DEBUG || TESTING
            WriteAcquisitions++;
#endif
        }

        internal void ExitWrite()
        {
            if (!_writing) return;
            _writer.Unlock(SharedMemoryLayout.Write);
            _writing = false;
        }

        private static long Slot(int slot)
        {
            if (slot < 0 || slot >= 65536) throw new ArgumentOutOfRangeException(nameof(slot));
            return SharedMemoryLayout.SlotLocks + slot;
        }

        internal static long Liveness(int slot) => Slot(slot) - SharedMemoryLayout.SlotLocks + SharedMemoryLayout.LivenessLocks;

        public void Dispose()
        {
            // Closing descriptions releases even on another thread or after failure.
            _writer?.Dispose();
            _probe?.Dispose();
            _owner?.Dispose();
        }
    }
}
