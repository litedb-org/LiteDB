using System;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        // Caller owns main. Protected snapshots never bypass ordinary admission.
        private LiteEngine TakeLingerSnapshot(bool abandoned)
        {
#if NET8_0_OR_GREATER
            if (this.CanScope && _settings.SharedOneFile && _settings.SharedLinger > 0)
            {
                var snapshot = (_readers as SharedMemoryReaders)?.Table.ProtectedSnapshot.Take(abandoned);
                if (snapshot == null) return null;
                // A connection that may scan an unmigrated file parked it. One that refuses such a file opens its own, which throws.
                // One that may rebuild outdated computed indexes does that first, as in TryOpenSnapshot. A 5.x file waits for
                // the first write: a read must not fail because another process keeps its conversion from starting.
                if (!snapshot.IndexesOrdered ? !_settings.ReadOnly || _settings.LegacyIndexScan
                    : _settings.ReadOnly || !snapshot.ComputedIndexesOutdated || _settings.ComputedIndexRebuildPostponed) return snapshot;
                snapshot.Dispose();
            }
#endif
            return null;
        }

        private LiteEngine ParkLingerSnapshot(LiteEngine snapshot)
        {
#if NET8_0_OR_GREATER
            if (this.CanScope && _settings.SharedOneFile && _settings.SharedLinger > 0 && snapshot.CanRetainSharedSnapshot)
            {
                (_readers as SharedMemoryReaders).Table.ProtectedSnapshot.Park(snapshot);
                return null;
            }
#endif
            return snapshot;
        }

        /// <summary>
        /// The idle checkpoint (linger design v2.1 section 3.2, rule of the orchestrator's decision
        /// after review r-linger-onp5): the last connection of a process, when it is writable and the
        /// WAL has content, completes the data file before its participant may go idle, whether or
        /// not this process committed, unless another process that may write is attached and in use.
        /// Runs on the disposing thread before the connection is marked disposed, inside the writer
        /// tenure this connection holds and can enter without waiting. A connection whose tenure has
        /// ended (a read-only or idle peer asked for main, for a read) or that never took one makes
        /// ONE attempt to take it again, bounded by <see cref="IdleReacquireBound"/>. Anything else,
        /// and an attempt that does not get main within the bound, means "not done": Dispose
        /// continues as without linger and the close reports the lapse. Never throws.
        /// </summary>
        private void IdleCheckpoint()
        {
#if NET8_0_OR_GREATER
            // Shared linger off: nothing of this step exists.
            if (_settings.SharedLinger <= 0) return;
            var facade = _readers as SharedMemoryReaders;
            var table = facade?.Table;
            if (table == null) return;
            // A read-only connection never writes, so it is never made to; it leaves the decision of
            // the participant's last writable connection, which the close reports, as it is.
            if (!this.UsesMappedTenure) { IdleStage("skip:not-due"); return; }
            // The close that follows reports this decision if it leaves WAL content.
            table.IdleDecision = null;
            try
            {
                // The participant's last writable connection (read-only connections of this process may
                // remain: the step uses this connection's own tenure and core, never theirs).
                if (!table.LastWritableToLeave(facade)) { IdleStage("skip:not-due"); return; }
                // A result of this process is still open: the step is not attempted, and the close
                // that ends with that result says so if it leaves WAL content.
                if (table.HasReaders)
                {
                    table.IdleDecision = SharedIdleSkip.NotAttempted;
                    IdleStage("skip:not-due");
                    return;
                }
                // From here on this process is leaving: another writable leaver does not count it in use.
                table.PublishLeaving();
                // WAL truncation's one definition of empty: an emptied encrypted log keeps its preamble.
                if (_settings.SharedLogIsEmpty()) { IdleStage("skip:log-empty"); return; }
                // Not from inside one of this connection's own calls or callbacks.
                if (this.AdmittedDepth() != 0)
                {
                    table.IdleDecision = SharedIdleSkip.Reentrant;
                    IdleStage("skip:reentrant");
                    return;
                }
                // Another attached process in use that may write is the later writable leaver: the
                // duty is its own. Peers that are all idle (or draining), leaving, or in use with
                // read-only access only do not prevent the step: this is the last writable leaver.
                // The checkpoint backfills and syncs everything no reader lease of any process still
                // needs, and empties the WAL where truncation is allowed. Idle peers leave at their
                // next tick because the content words moved; whoever detaches last empties the WAL.
                if (table.HasPeerInUse())
                {
                    Reachability.Sometimes("refusal:linger-idle-checkpoint-peer");
                    table.IdleDecision = SharedIdleSkip.PeerAttached;
                    IdleStage("skip:peer");
                    return;
                }
                // Q2 (owner decision 2026-12-17): a connection that opted out of durable commits, of a
                // participant that made such commits, defers the checkpoint of a small WAL to the
                // participant's drain. Its tenure ends with a synced, published WAL (Q1), the participant
                // may then go idle next to it (the stamp covers the WAL), and the drain at the end of the
                // interval completes the data file. A WAL at the close threshold is checkpointed here as
                // before, so it stays small for the next opener; a request that committed nothing
                // completes what it found, as before.
                if (!_settings.DurableCommits && table.CommittedOptedOut &&
                    LogLength(_settings.Filename) < (long)CLOSE_CHECKPOINT_PAGES * Constants.PAGE_SIZE)
                {
                    Reachability.Sometimes("situation:linger-idle-checkpoint-deferred");
                    IdleStage("skip:deferred");
                    return;
                }
                IdleStage("due");
                var pin = _pin;
                var reacquired = false;
                // A reacquired pin is a call of this connection: its own frame and admission, as Call has.
                var frame = default(SharedCallFrames.Scope);
                if (pin == null || !pin.TryEnterIdle())
                {
                    // A live tenure busy on another thread of this connection is not taken over, and a
                    // pending recovery (a stopped core's uncertain fence, a dead writer) is left to the
                    // next ordinary opener: Dispose makes no attempt then. (A writer that dies during the
                    // attempt is recovered by the reacquired pin's ordinary open, as by any opener.)
                    if ((pin == null || !pin.Accepting) && _engine?.StorageUncertain != true && !table.RecoveryPending)
                    {
                        frame = this.OwnershipFrame(this.CallRetains);
                        try { pin = this.ReacquireForIdleCheckpoint(); }
                        catch { frame.Dispose(); this.EndAdmissions(0); throw; }
                        reacquired = pin != null;
                        if (!reacquired) { frame.Dispose(); this.EndAdmissions(0); }
                    }
                    else pin = null;
                    if (pin == null)
                    {
                        Reachability.Sometimes("refusal:linger-idle-checkpoint-no-tenure");
                        table.IdleDecision = SharedMemoryReaderTable.IdleNoTenure;
                        IdleStage("skip:no-tenure");
                        return;
                    }
                }
                try
                {
                    IdleStage("entered");
                    // CHECKPOINT = 0 disables close checkpoints, here too.
                    if (_engine.Pragma(Pragmas.CHECKPOINT).AsInt32 <= 0)
                    {
                        Reachability.Sometimes("refusal:linger-idle-checkpoint-disabled");
                        table.IdleDecision = SharedIdleSkip.CheckpointDisabled;
                        IdleStage("skip:disabled");
                        return;
                    }
                    table.ValidateWriter();
                    _engine.Checkpoint();
                    // A reader lease at an older version keeps later commits out of the data file.
                    table.IdleDecision = _engine.DataFileComplete ? SharedMemoryReaderTable.IdleRan : SharedIdleSkip.LeaseHeld;
                    Reachability.Sometimes("maintenance:linger-idle-checkpoint");
                    IdleStage("checkpointed");
                }
                // A stopped core leaves through its forced release, which this waits for.
                finally
                {
                    try { this.CloseDatabase(pin); }
                    finally { if (reacquired) { frame.Dispose(); this.EndAdmissions(0); } }
                }
            }
            catch (Exception error)
            {
                // Not clean: the participant will not linger and the WAL stays authoritative.
                UninterruptedLock.HandBack(error);
                Reachability.Sometimes("refusal:linger-idle-checkpoint-failed");
                table.IdleDecision = SharedMemoryReaderTable.IdleFailed;
                SharedDiagnostics.Failed(_settings.Filename, error);
                IdleStage("failed");
            }
#endif
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// One attempt to take the writer tenure again for the idle checkpoint, through the ordinary
        /// pin start (writer request, turnstile, main mutex, then the &lt;db&gt;-lock), with every wait
        /// of it inside one isolated budget of <see cref="IdleReacquireBound"/>. Null when the
        /// connection cannot start a pin here or main is not owned within the bound. Holds nothing
        /// while it waits: no table gate, no bootstrap mutex, no exclusive DMS.
        /// </summary>
        private SharedMutexPin ReacquireForIdleCheckpoint()
        {
            if (!this.CanPin()) return null;
            IdleStage("reacquire");
            var waited = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using (new TransactionWaitBudget(IdleReacquireBound, _mutexName, isolated: true)) return this.StartPin();
            }
            catch (LiteException error) when (error.ErrorCode == LiteException.LOCK_TIMEOUT)
            {
                Reachability.Sometimes("refusal:linger-idle-reacquire-timeout");
                IdleStage("reacquire-timeout");
                return null;
            }
            finally { LastReacquireWait = waited.Elapsed; }
        }

        // The physical WAL length (0 when absent); a length that cannot be read never defers a checkpoint.
        private static long LogLength(string filename)
        {
            try
            {
                var log = new System.IO.FileInfo(FileHelper.GetLogFile(filename));
                return log.Exists ? log.Length : 0;
            }
            catch (Exception) { return long.MaxValue; }
        }

        /// <summary>The bound of the idle step's one tenure reacquisition: the lease drain's bound.</summary>
        internal static readonly TimeSpan IdleReacquireBound = TimeSpan.FromMilliseconds(WalIndexService.MAX_DRAIN_MILLISECONDS);
#if DEBUG || TESTING
        /// <summary>Tests: how long the last reacquisition waited, whatever its outcome.</summary>
        internal static TimeSpan LastReacquireWait;
#else
        private static TimeSpan LastReacquireWait { set { } }
#endif
#endif

#if NET8_0_OR_GREATER
#if DEBUG || TESTING
        /// <summary>Test injector: "skip:reason"; "due" once a checkpoint is due and before the tenure is
        /// entered; "entered" and "checkpointed" inside it; "failed" after a caught failure.</summary>
        internal static Action<string> IdleCheckpointStage;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void IdleStage(string stage)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("IdleCheckpointStage");
            IdleCheckpointStage?.Invoke(stage);
#endif
        }
#endif
    }
}
