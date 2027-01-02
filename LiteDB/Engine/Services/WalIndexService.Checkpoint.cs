using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Utils;
using static LiteDB.Constants;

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

        /// <summary>
        /// Every committed version is in the data file: the WAL index is empty (truncated or never
        /// written) or the last checkpoint backfilled up to the current read version. False after a
        /// checkpoint that a reader lease held at an older version.
        /// </summary>
        internal bool DataFileComplete
        {
            get
            {
                using (UninterruptedLock.EnterRead(_indexLock)) { return _index.Count == 0 || _backfillVersion >= _currentReadVersion; }
            }
        }

        /// <summary>
        /// Keep a read version in the log until it is unpinned: the current one, or <paramref name="pinned"/>, which a
        /// snapshot must still have pinned.
        /// </summary>
        internal int PinSnapshot(TransactionPages write = null, int? pinned = null)
        {
            using (UninterruptedLock.EnterWrite(_indexLock))
            {
                var version = pinned ?? (write != null ? _currentReadVersion : Math.Min(_currentReadVersion, _disk.CommitReadVersionLimit));
                if (write != null) _disk.CaptureCommitDependency(write);
#if DEBUG || TESTING
                SnapshotCaptured?.Invoke();
#endif
                _snapshots.TryGetValue(version, out var count);
                ENSURE(pinned == null || count > 0, "only a pinned version can be pinned again");
                _snapshots[version] = count + 1;
                return version;
            }
        }

        internal void UnpinSnapshot(int version)
        {
            using (UninterruptedLock.EnterWrite(_indexLock))
            {
                if (--_snapshots[version] == 0) _snapshots.Remove(version);
            }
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
        /// registry cannot be inspected. <paramref name="soleParticipant"/>: see <see cref="SharedReaders"/>.
        /// </summary>
        public bool TryDrain(bool soleParticipant = false)
        {
            this.TryCheckpoint(rationed: false, drain: true, soleParticipant: soleParticipant);
            return _disk.GetFileLength(FileOrigin.Log) == 0;
        }

        /// <summary>
        /// Snapshot versions other connections hold, or null when the registry cannot be
        /// inspected. A caller that proved it is the only participant (a mapped legacy
        /// conversion holds the bootstrap mutex and exclusive DMS, so no other process can be
        /// attached or attach, and admission excludes every other family) asks this process
        /// alone, also while its own registry is not published yet and so cannot be inspected.
        /// Being the only process does not mean that nobody reads: another connection of this
        /// process may hold a snapshot.
        /// </summary>
        private int[] SharedReaders(bool soleParticipant) =>
            soleParticipant && _signals is IWriteAdmissionSignals mapped ? mapped.LocalReaders()
                : _sharedReaders == null ? new int[0] : _sharedReaders();

        public int TryCheckpoint() => this.TryCheckpoint(rationed: false);

        public int TryAutoCheckpoint() => this.TryCheckpoint(rationed: true);

        /// <summary>
        /// Checkpoint on engine close. A close that can reclaim always runs; shared
        /// engines ration partial work under live leases like commits do. A log that goes with the
        /// engine is copied up to its last commit, whatever the calls still pin that this close cut
        /// off: they can read nothing any more (<see cref="DiskReader.Abandon"/>).
        /// </summary>
        public int TryCloseCheckpoint() => this.TryCheckpoint(rationed: _rationClose, closing: true);

        /// <summary>
        /// Backfill only committed versions visible to every snapshot. Frames that
        /// no live or future snapshot can resolve are cleared and become reusable.
        /// </summary>
        private int TryCheckpoint(bool rationed, bool drain = false, bool soleParticipant = false, bool closing = false)
        {
            var stopBegun = false;
            var stopOwned = false;
            var refused = false;
            try { return TryCheckpointCore(rationed, drain, soleParticipant, closing && _disk.LogIsVolatile, closing || drain, ref refused, ref stopBegun, ref stopOwned); }
            catch (Exception error)
            {
                if (!refused) _disk.StopAfterCheckpointFailure(error, stopBegun, stopOwned);
                throw;
            }
        }

        /// <summary>
        /// The wait for this process's transactions. It can also end with an exception: a wait that only its
        /// own caller could end, a close. Nothing is locked or written by then, so the engine
        /// goes on (<paramref name="refused"/>).
        /// </summary>
        private bool TryEnterExclusive(int wait, out bool mustExit, ref bool refused)
        {
            refused = true;
            var entered = _locker.TryEnterExclusive(out mustExit, waitForReaders: wait != 0,
                milliseconds: wait != 0 ? wait : NO_WAIT_MILLISECONDS);
            refused = false;
            return entered;
        }

        private int TryCheckpointCore(bool rationed, bool drain, bool soleParticipant, bool last, bool closing, ref bool refused, ref bool stopBegun, ref bool stopOwned)
        {
            // A commit that passed its last check may be writing its first frame just now. A log file would
            // keep it, but this is the last look at a log that goes with the engine: wait for the commit.
            if (!last && _disk.GetFileLength(FileOrigin.Log) == 0) return 0;
            // No checkpoint writes or syncs through handles a recorded failure stopped.
            _disk.RequireNoWriteFailure();
            // One-file Shared may empty the WAL next to attached processes: reader leases and
            // the structural fence protect them. A legacy-format drain still needs sole access.
            var mapped = _signals as IWriteAdmissionSignals;
            var peers = !drain && mapped != null && mapped.TruncateWithPeers;
            // Acquire transaction exclusion before the index lock. Snapshot disposal
            // needs the index lock, so waiting for transactions while holding it deadlocks.
            var readerWait = rationed ? _backoff.ClaimWaitingAttempt() : READER_WAIT_MILLISECONDS;
#if DEBUG || TESTING
            if (readerWait != 0) readerWait = _disk.ReaderWaitOverride ?? readerWait;
#endif
            var wait = readerWait != 0;
            if (_signals is IOptOutRepairSignals repairable)
            {
                // A non-waiting attempt changes nothing while any reader lease is visible: without a
                // wait it can only reclaim, and a lease refuses that. Skip it before the repair, whose
                // WAL sync would buy nothing (AS2-PERF-01). The fence stays intact; a waiting attempt,
                // the end of the tenure and the next non-waiting attempt without a lease repair it.
                if (!wait && _disk.OptedOutFence && repairable.OptedOutLeaseVisible)
                {
                    _disk.ReportCheckpoint("refused:lease");
                    return 0;
                }
                // A fence set only by this writer's opted-out commits is repaired first: the checkpoint
                // syncs the WAL before backfill anyway, and a fenced scan would refuse it (Q1).
                this.RepairOptedOutPublication();
            }
            // A non-waiting attempt next to attached processes can only truncate where no lease is
            // visible. Look first, without the fence or a lock: a lease seen here means the attempt
            // would change nothing, and skipping is always safe. An empty or unknown scan goes on
            // to the fenced scan that decides.
            if (peers && !wait && _sharedReaders != null)
            {
                var visible = _sharedReaders();
                if (visible != null && visible.Length != 0)
                {
                    _disk.ReportCheckpoint("refused:lease");
                    return 0;
                }
            }
            // A rationed waiting attempt that leaves the WAL in place pays for itself (see Completed).
            var costed = peers && rationed && wait;
            Exception failure = null;
            var started = costed ? _backoff.Now() : 0;
            var outcome = "refused:local-transaction";
            var exclusive = this.TryEnterExclusive(readerWait, out var mustExit, ref refused);
            // Partial work under readers costs a WAL scan and several syncs.
            // A commit only pays for it on the same back-off as the waiting attempt.
            if (!exclusive && !wait)
            {
                _disk.ReportCheckpoint(outcome);
                return 0;
            }
            // An interrupted checkpoint finishes: one that ends after its first write stops the engine.
            UninterruptedLock commit = default, index = default, writer = default;
            var structural = false;
            IDisposable truncate = null;
            try
            {
                // A coordinator's clients open snapshots without a lock: tell them before
                // the lease scan, so a snapshot registered after it is never accepted.
                if (_signals != null)
                {
                    _signals.StructuralBegin();
                    structural = true;
                }
                // Scanning lease files is filesystem work; keep it outside the index
                // lock. The database mutex already orders it with lease registration.
                // Next to attached processes the scan decides a truncation: it is refused
                // (unknown) unless the fence is open at the scan itself. A drain (the only caller
                // that may pass soleParticipant) never takes the peer path.
                var shared = peers ? mapped.FencedReaders() : this.SharedReaders(soleParticipant);
                // Null means the external reader registry could not be inspected.
                // Neither backfill nor reclamation is safe without the oldest
                // snapshot version, so leave the WAL untouched and retry later.
                if (shared == null) { outcome = "unreadable"; return 0; }
                // A waiting attempt outwaits the leases it can see: the fence admits no new one.
                if (peers && wait && exclusive && shared.Length != 0)
                {
                    shared = this.DrainLeases(shared, mapped.FencedReaders);
                    if (shared == null) { outcome = "unreadable"; return 0; }
                    // Still leased after the wait: a reader that stays. Writers go on; say so.
                    if (shared.Length != 0)
                        mapped.WalHeld(_disk.GetFileLength(FileOrigin.Log), this.CheckpointThreshold(), shared.Min());
                }
                _disk.CheckpointStage("before-commit-lock");
                commit = UninterruptedLock.Enter(_getCommitLock());
                _disk.CheckpointStage("before-index-lock");
                index = UninterruptedLock.EnterWrite(_indexLock);
                writer = UninterruptedLock.Enter(_disk.WalWriterLock);
                // Admission may have passed before a failing WAL writer published its stop.
                _disk.RequireNoWriteFailure();
                // Not after a Dispose, or beside it: it closes the log, which a failed sync here could not write again.
                if (!closing && _disk.EngineClosing)
                {
                    // The commit that asked for this one looks what became of it (LiteEngine.CheckpointAfterCommit).
                    if (rationed) { outcome = "refused:closing"; return 0; }
                    refused = true;
                    throw LiteException.EngineDisposed();
                }
                if (last && _disk.GetFileLength(FileOrigin.Log) == 0) { outcome = "nothing:empty"; return 0; }
                var live = last ? Array.Empty<int>() : this.LiveVersions(shared);
                var target = live.Length == 0 ? _currentReadVersion : live[0];
                var whole = target == _currentReadVersion;
                var reclaim = exclusive && live.Length == 0;
                var why = !exclusive ? "local-transaction" : shared.Length != 0 ? "lease" : live.Length != 0 ? "local-snapshot" : "gate";
                if (reclaim && mapped != null && !peers)
                {
                    // No live snapshots is enough for backfill, but an idle process
                    // still owns its mapping and WAL incarnation. DMS conversion also
                    // excludes attach until the new incarnation has been published.
                    truncate = mapped.TryEnterTruncate();
                    reclaim = truncate != null;
                }
                if (drain && !reclaim) { outcome = "refused:" + why; return 0; }
                // A drain (legacy conversion) runs before the open trims partial pages. Trim them
                // now, before this checkpoint appends its header journal at the physical WAL end:
                // a torn legacy frame completed by journal bytes would pass as a committed page.
                if (drain) _disk.TrimTrailingPages();
                // Exclusion alone does not mean readers are gone: snapshots and
                // shared leases survive it. Only a reclaiming checkpoint ends the
                // back-off; otherwise an unclaimed commit skips partial work, which
                // starts with a full WAL validation.
                if (reclaim) _backoff.Reset();
                else if (!wait) { outcome = "refused:" + why; return 0; }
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

                var obsolete = reclaim || last ? new List<long>() : this.FindObsoleteFrames(live);
                if (pages.Count == 0 && obsolete.Count == 0 && !reclaim) { outcome = "nothing:" + why; return 0; }

                // WAL must be durable before its pages can reach the data file.
                // The data flush completes before truncation can become durable.
                var retirement = _disk.PrepareRetirement(obsolete);
                // Two- and one-sync modes publish the next salt with the data (docs/checkpoint-modes.md).
                var syncs = _disk.CheckpointSyncsFor(reclaim && !drain, retirement);
                // Retirement appends witness records, invalidating the earlier byte hash.
                _disk.SyncLogBeforeCheckpoint(retirement == null ? verifiedBody : null, syncs);
                _disk.ReserveCheckpointSpace(pages);
                _disk.WriteDataDisk(_disk.ReadCheckpointPages(pages), publishGeneration: syncs != 4);
                _backfillVersion = target;

                if (reclaim && peers)
                {
                    // Everything is backfilled and synced. Only now, and only for the steps that
                    // remove WAL data, keep other processes from attaching or leaving. Busy: this
                    // attempt ends as a complete backfill and the next commit tries again.
                    _disk.CheckpointStage("before-reset-lease");
                    truncate = mapped.TryEnterReset();
                    reclaim = truncate != null;
                    why = "bootstrap";
                }
                outcome = reclaim ? "truncating" : (why == "bootstrap" ? "backfilled:" : "partial:") + why;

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
                    if (syncs == 4) _disk.RotateWalSalt();
                    else _disk.AdvanceWalGeneration();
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
                    outcome = "truncated";
                }
                // For a log file, its syncs decide. Not before the header is synced too: such a database has no
                // journal that would repair a torn one.
                if (whole && _disk.LogIsVolatile) _disk.CommitsSaved();
                return pages.Count;
            }
            catch (Exception error) when ((failure = error) != null && writer.Taken)
            {
                // Stop before the WAL writer is released (see DiskService.BeginCheckpointStop).
                stopBegun = _disk.BeginCheckpointStop(error, closing, out stopOwned);
                throw;
            }
            finally
            {
                writer.Dispose();
                index.Dispose();
                commit.Dispose();
                if (mustExit) _locker.ExitExclusive();
                try
                {
                    try { if (structural) _signals.StructuralEnd(_currentReadVersion); }
                    finally
                    {
                        try { truncate?.Dispose(); }
                        finally
                        {
                            if (costed && outcome != "truncated") _backoff.Completed(started);
                            _disk.ReportCheckpoint(outcome);
                        }
                    }
                }
                // The failure stopped the engine, so these refuse too, usually with an error that wraps it (#2803).
                catch (Exception cleanup) when (failure != null)
                {
                    if (!ReferenceEquals(cleanup.InnerException, failure)) failure.Attach(SecondaryFailure.CheckpointRelease, cleanup);
                }
            }
        }
    }
}
