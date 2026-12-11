using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    internal partial class WalIndexService
    {
        private readonly Dictionary<int, int> _snapshots = new Dictionary<int, int>();
        private readonly Func<int[]> _sharedReaders;
        private int _backfillVersion;
        private readonly Dictionary<int, long> _confirmationPositions = new Dictionary<int, long>();

#if DEBUG || TESTING
        internal Action SnapshotCaptured;
        internal int SnapshotCount => _snapshots.Values.Sum();
        internal int BackfillVersion => _backfillVersion;
#endif

        internal int PinSnapshot(TransactionPages write = null)
        {
            _indexLock.EnterWriteLock();
            try
            {
                var version = write != null ? _currentReadVersion : Math.Min(_currentReadVersion, _disk.CommitReadVersionLimit);
                if (write != null) _disk.CaptureCommitDependency(write);
#if DEBUG || TESTING
                SnapshotCaptured?.Invoke();
#endif
                _snapshots.TryGetValue(version, out var count);
                _snapshots[version] = count + 1;
                return version;
            }
            finally { _indexLock.ExitWriteLock(); }
        }

        internal void UnpinSnapshot(int version)
        {
            _indexLock.EnterWriteLock();
            try
            {
                if (--_snapshots[version] == 0) _snapshots.Remove(version);
            }
            finally { _indexLock.ExitWriteLock(); }
        }

        /// <summary>
        /// Ascending snapshot versions of this process and of shared readers.
        /// The caller owns the index write lock.
        /// </summary>
        private int[] LiveVersions(int[] shared)
        {
            var limit = _disk.CommitReadVersionLimit;
            return _snapshots.Keys.Concat(shared).Concat(limit == int.MaxValue ? Array.Empty<int>() : new[] { limit })
                .Concat(_disk.PendingCommitVersions)
                .Distinct().OrderBy(version => version).ToArray();
        }

        public int Checkpoint() => this.TryCheckpoint(rationed: false);

        /// <summary>
        /// Backfill every frame and empty the WAL, or change nothing and return false: when a
        /// snapshot of this or another process may still read the WAL, or the shared reader
        /// registry cannot be inspected.
        /// </summary>
        public bool TryDrain()
        {
            this.TryCheckpoint(rationed: false, drain: true);
            return _disk.GetFileLength(FileOrigin.Log) == 0;
        }

        /// <summary>
        /// Whether a drain would change nothing now because another connection may read the WAL:
        /// it is not empty and a shared reader holds a snapshot, or the registry cannot be inspected.
        /// </summary>
        public bool DrainBlocked()
        {
            if (_disk.GetFileLength(FileOrigin.Log) == 0) return false;
            var shared = _sharedReaders == null ? new int[0] : _sharedReaders();
            return shared == null || shared.Length > 0;
        }

        public int TryCheckpoint() => this.TryCheckpoint(rationed: false);

        public int TryAutoCheckpoint() => this.TryCheckpoint(rationed: true);

        /// <summary>
        /// Checkpoint on engine close. A close that can reclaim always runs; shared
        /// engines ration partial work under live leases like commits do.
        /// </summary>
        public int TryCloseCheckpoint() => this.TryCheckpoint(rationed: _rationClose);

        /// <summary>
        /// Backfill only committed versions visible to every snapshot. Frames that
        /// no live or future snapshot can resolve are cleared and become reusable.
        /// </summary>
        private int TryCheckpoint(bool rationed, bool drain = false)
        {
            var stopBegun = false;
            var stopOwned = false;
            try { return TryCheckpointCore(rationed, drain, ref stopBegun, ref stopOwned); }
            catch (Exception error)
            {
                _disk.StopAfterCheckpointFailure(error, stopBegun, stopOwned);
                throw;
            }
        }

        // Probe: the gate refused truncation; with backoff-refused a commit does not ask again
        // until the next rationed waiting attempt.
        private bool _probeGateRefused;

        private int TryCheckpointCore(bool rationed, bool drain, ref bool stopBegun, ref bool stopOwned)
        {
            var probe = TenureProbe.Now();
            var outcome = "ckpt.outcome.unknown";
            try { return TryCheckpointProbed(rationed, drain, ref stopBegun, ref stopOwned, ref outcome); }
            finally { TenureProbe.Time(outcome, probe); }
        }

        private int TryCheckpointProbed(bool rationed, bool drain, ref bool stopBegun, ref bool stopOwned, ref string outcome)
        {
            if (_disk.GetFileLength(FileOrigin.Log) == 0) { outcome = "ckpt.outcome.empty-wal"; return 0; }
            if (rationed && TenureProbe.BackoffRefused && _probeGateRefused && !_backoff.CanClaim())
            { outcome = "ckpt.outcome.skipped-after-gate-refusal"; return 0; }
            // No checkpoint writes or syncs through handles a recorded failure stopped.
            _disk.RequireNoWriteFailure();

            // Acquire transaction exclusion before the index lock. Snapshot disposal
            // needs the index lock, so waiting for transactions while holding it deadlocks.
            var wait = !rationed || _backoff.TryClaimWaitingAttempt();
            var timeout = wait ? READER_WAIT_MILLISECONDS : NO_WAIT_MILLISECONDS;
            var exclusive = _locker.TryEnterExclusive(out var mustExit, waitForReaders: wait, milliseconds: timeout);
            // Partial work under readers costs a WAL scan and several syncs.
            // A commit only pays for it on the same back-off as the waiting attempt.
            if (!exclusive && !wait) { outcome = "ckpt.outcome.local-transaction-no-wait"; return 0; }
            var indexEntered = false;
            var commitEntered = false;
            var writerEntered = false;
            var structural = false;
            IDisposable truncate = null;
            object commitLock = null;
            try
            {
                commitLock = _getCommitLock();
                // A coordinator's clients open snapshots without a lock: tell them before
                // the lease scan, so a snapshot registered after it is never accepted.
                if (_signals != null)
                {
                    _signals.StructuralBegin();
                    structural = true;
                }
                // Scanning lease files is filesystem work; keep it outside the index
                // lock. The database mutex already orders it with lease registration.
                var shared = _sharedReaders == null ? new int[0] : _sharedReaders();
                // Null means the external reader registry could not be inspected.
                // Neither backfill nor reclamation is safe without the oldest
                // snapshot version, so leave the WAL untouched and retry later.
                if (shared == null) { outcome = "ckpt.outcome.registry-unreadable"; return 0; }
                _disk.CheckpointStage("before-commit-lock");
                System.Threading.Monitor.Enter(commitLock, ref commitEntered);
                _disk.CheckpointStage("before-index-lock");
                _indexLock.EnterWriteLock();
                indexEntered = true;
                System.Threading.Monitor.Enter(_disk.WalWriterLock, ref writerEntered);
                // Admission may have passed before a failing WAL writer published its stop.
                _disk.RequireNoWriteFailure();
                var live = this.LiveVersions(shared);
                var target = live.Length == 0 ? _currentReadVersion : live[0];
                var reclaim = exclusive && live.Length == 0;
                // Probe: why this attempt cannot truncate. One attempt can have several pins.
                var why = "gate";
                if (!exclusive) { TenureProbe.Hit("ckpt.pin.local-transaction"); why = "local-transaction"; }
                if (shared.Length != 0) { TenureProbe.Hit("ckpt.pin.peer-or-facade-lease"); why = "lease"; }
                if (_snapshots.Count != 0) { TenureProbe.Hit("ckpt.pin.local-snapshot"); why = "local-snapshot"; }
                if (live.Length != 0 && shared.Length == 0 && _snapshots.Count == 0)
                { TenureProbe.Hit("ckpt.pin.pending-commit"); why = "pending-commit"; }
                if (reclaim && _signals is IWriteAdmissionSignals mapped)
                {
                    // No live snapshots is enough for backfill, but an idle process
                    // still owns its mapping and WAL incarnation. DMS conversion also
                    // excludes attach until the new incarnation has been published.
                    truncate = mapped.TryEnterTruncate();
                    reclaim = truncate != null;
                    TenureProbe.Hit(reclaim ? "ckpt.gate.granted" : "ckpt.gate.refused");
                    _probeGateRefused = !reclaim;
                }
                else if (reclaim) TenureProbe.Hit("ckpt.gate.not-mapped");
                outcome = reclaim ? "ckpt.outcome.truncated"
                    : wait ? "ckpt.outcome.partial-work." + why : "ckpt.outcome.refused-no-wait." + why;
                TenureProbe.Hit("ckpt.wal-mb-at-decision", _disk.GetFileLength(FileOrigin.Log) >> 20);
                if (drain && !reclaim) return 0;
                // A drain (legacy conversion) runs before the open trims partial pages. Trim them
                // now, before this checkpoint appends its header journal at the physical WAL end:
                // a torn legacy frame completed by journal bytes would pass as a committed page.
                if (drain) _disk.TrimTrailingPages();
                // Exclusion alone does not mean readers are gone: snapshots and
                // shared leases survive it. Only a reclaiming checkpoint ends the
                // back-off; otherwise an unclaimed commit skips partial work, which
                // starts with a full WAL validation.
                if (reclaim) _backoff.Reset();
                else if (!wait) return 0;
#if DEBUG || TESTING
                if (!reclaim) Reachability.Sometimes("maintenance:checkpoint-during-active-readers");
#endif
                var verifiedBody = this.ValidateCheckpoint();

                var pages = new List<PagePosition>();
                foreach (var entry in _index)
                {
                    var version = entry.Value.LastOrDefault(item => item.Key <= target);
                    if (version.Key > _backfillVersion)
                    {
                        pages.Add(new PagePosition(entry.Key, version.Value));
                    }
                }

                var obsolete = reclaim ? new List<long>() : this.FindObsoleteFrames(live);
                TenureProbe.Hit("ckpt.pages-backfilled", pages.Count);
                TenureProbe.Hit("ckpt.frames-reclaimed", obsolete.Count);
                if (pages.Count == 0 && obsolete.Count == 0 && !reclaim) { outcome = outcome.Replace("partial-work", "partial-nothing-to-do"); return 0; }

                // WAL must be durable before its pages can reach the data file.
                // The data flush completes before truncation can become durable.
                var retirement = _disk.PrepareRetirement(obsolete);
                // Retirement appends witness records, invalidating the earlier byte hash.
                _disk.SyncLogBeforeCheckpoint(retirement == null ? verifiedBody : null);
                _disk.WriteDataDisk(_disk.ReadCheckpointPages(pages));
                _backfillVersion = target;

                if (!reclaim) _disk.CompletePartialCheckpoint(retirement);

                if (obsolete.Count > 0)
                {
                    Reachability.Sometimes("maintenance:checkpoint-reclaims-under-live-readers");
                    _disk.ReclaimLogPages(obsolete);
                }

                if (reclaim)
                {
                    // Clear takes the same non-recursive lock; perform its steps here.
                    _disk.ClearSchemaCache();
                    _disk.Cache.Clear();
                    _disk.CheckpointStage("before-reclaim");
                    _disk.RotateWalSalt();
#if DEBUG || TESTING
                    _disk.TestCrashPoint("checkpoint-before-clear");
#endif
                    _disk.SetLength(0, FileOrigin.Log);
#if DEBUG || TESTING
                    _disk.TestCrashPoint("checkpoint-after-clear");
#endif
                    _disk.CheckpointStage("after-reclaim");
                    _confirmationPositions.Clear();
                    _confirmTransactions.Clear();
                    _index.Clear();
                    _lastTransactionID = 0;
                    _currentReadVersion = 0;
                    _backfillVersion = 0;
                }
                return pages.Count;
            }
            catch (Exception error) when (writerEntered)
            {
                // Stop before the WAL writer is released (see DiskService.BeginCheckpointStop).
                stopBegun = _disk.BeginCheckpointStop(error, out stopOwned);
                throw;
            }
            finally
            {
                if (writerEntered) System.Threading.Monitor.Exit(_disk.WalWriterLock);
                if (indexEntered) _indexLock.ExitWriteLock();
                if (commitEntered) System.Threading.Monitor.Exit(commitLock);
                if (mustExit) _locker.ExitExclusive();
                try { if (structural) _signals.StructuralEnd(_currentReadVersion); }
                finally { truncate?.Dispose(); }
            }
        }
    }
}
