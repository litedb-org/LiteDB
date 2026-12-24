#if NET8_0_OR_GREATER
using System;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // Idle retention (Shared linger). Only a clean participant lingers, and nothing
    // retained across the interval is reused unless the files still match its stamp.
    internal sealed partial class SharedMemoryReaderTable
    {
        private bool _idle;
        // Each idle interval has its own number, so a tick that copied the set before the
        // interval ended can never close a reused participant or its next interval.
        private long _idleInterval, _idleIntervals, _idleDeadline;
        // Set only while idle: the clean state the interval started from.
        private SharedIdleStamp _stamp;
        // The running close began from the idle state (expiry or explicit release).
        private bool _closeFromIdle;
        private Thread _closeThread;
        // This process published a commit since the participant last became active.
        private volatile bool _committed;
        // Some of those commits opted out of durability (Q2): only then may the idle checkpoint be deferred.
        private volatile bool _optedOut;
        /// <summary>This process made a commit that opted out of durability since the participant last became active.</summary>
        internal bool CommittedOptedOut => _optedOut;
        // The exclusive sequence (design 7.1) read when the current idle interval began; a tick that
        // finds another value leaves at once (an exclusive requester elsewhere is waiting).
        private long _idleExclusive;
        // The running close from idle was started by an exclusive request: it never sweeps. The
        // requester holds the coordination lock (DMS) or the bootstrap mutex while it waits, so a
        // sweep could only wait for it (2 s for the bootstrap mutex a maintenance holds) and then find
        // it attached; the requester opens the files itself and replays the WAL (design 3.5).
        private bool _requestedDrain;
        /// <summary>
        /// Why the last connection's idle checkpoint was not attempted although it was due: one
        /// of <see cref="SharedIdleSkip"/>, "no-tenure", or <see cref="IdleFailed"/> after its
        /// failure was reported. Null when it ran, was not due, or found CHECKPOINT = 0 (the
        /// final close finds that itself). Read once, by the close.
        /// </summary>
        internal volatile string IdleDecision;
        internal const string IdleNoTenure = "no-tenure", IdleFailed = "failed", IdleRan = "ran";

        /// <summary>
        /// One event at the end of a close with Shared linger on (design 3.2, review F-A and
        /// F-D). It follows the outcome, not the skip: an exception that ended the final close
        /// is a failure; otherwise WAL content that is still there is reported with its reason
        /// when it was this participant's to finish, because it committed or because it was
        /// the last to leave. A read-only participant never writes, so when it leaves last the
        /// lapse is only reported. Foreign files are nobody's duty here and are not reported.
        /// </summary>
        private void ReportClose(SharedFinalCloseResult close, Exception failure, SharedLogSweep.Result sweep, string left)
        {
            if (Settings.SharedLingerMilliseconds <= 0) return;
            try
            {
                if (failure != null)
                {
                    Reachability.Sometimes("refusal:linger-final-close-failed");
                    SharedDiagnostics.Failed(Settings.Filename, failure);
                    return;
                }
                var reason = this.SkipReason(close, sweep, left);
                if (reason == null) return;
                // WAL truncation's one definition of empty: an emptied encrypted log keeps its preamble.
                if (Settings.SharedLogIsEmpty()) return;
                Reachability.Sometimes("refusal:linger-close-left-wal");
                SharedDiagnostics.Skipped(Settings.Filename, reason);
            }
            catch (Exception) { /* A report never fails a close. */ }
        }

        private string SkipReason(SharedFinalCloseResult close, SharedLogSweep.Result sweep, string left)
        {
            var decision = IdleDecision;
            // Its own failure was reported where it happened; foreign files are not ours, and
            // neither is content next to an idle participant whose content words never moved.
            if (close == SharedFinalCloseResult.Foreign || close == SharedFinalCloseResult.Unchanged || decision == IdleFailed) return null;
            // Read-only means no writable facade ever joined (phase 3, W1-14-1), not the first facade's settings.
            var readOnly = !WritableFinalClose;
            if (close == SharedFinalCloseResult.NotAlone)
            {
                // The sweep ran alone, so this process was the last to leave after all, and its own
                // cold close left content: report why, whoever committed it. What the idle step
                // decided before is not the reason.
                if (sweep == SharedLogSweep.Result.Swept) return left;
                // Someone else is attached. A writable leaver whose idle step was due reports (it made
                // a decision, or the step ran), and so does a process whose own commits are in the WAL.
                // A participant that cannot write has no sweep result to report.
                if (!_committed && decision == null) return null;
                switch (sweep)
                {
                    case SharedLogSweep.Result.Timeout: return SharedIdleSkip.SweepTimeout;
                    case SharedLogSweep.Result.Declined: return SharedIdleSkip.FinalCloseDeclined;
                    case SharedLogSweep.Result.Peer:
                        // The true reason: the step ran and backfilled everything (only the truncation
                        // is left to the attached process), or why it did not complete the data file.
                        return decision == IdleNoTenure ? SharedIdleSkip.NoTenureNotAlone
                            : decision == IdleRan ? SharedIdleSkip.SweepOwnedByOther
                            : decision ?? SharedIdleSkip.NotAttempted;
                    default: return null;
                }
            }
            // Alone: the last to leave. The caller reports only if the WAL still has content, and
            // then it is never silent: disabled by the user, or a close that did not empty it.
            if (readOnly) return SharedIdleSkip.ReadOnlyLastLeaver;
            return close == SharedFinalCloseResult.CheckpointDisabled ? SharedIdleSkip.CheckpointDisabled : SharedIdleSkip.FinalCloseDeclined;
        }
        internal bool Idle { get { using (UninterruptedLock.Enter(_gate)) return _idle; } }

        /// <summary>
        /// The sweep's cold participant: release its only reference and hand the outcome of its
        /// final close to the sweep, which is the one that reports. Never lingers, never sweeps.
        /// </summary>
        internal void ReleaseCold(Action<SharedFinalCloseResult, Exception> observe)
        {
            using (UninterruptedLock.Enter(_gate))
            {
                if (--_references != 0) throw new InvalidOperationException("The sweep's cold participant is still referenced.");
                _closing = true;
                _closeFromIdle = false;
            }
            this.CloseResources(drain: null, stamp: null, sweepAllowed: false, observe: observe);
        }

        /// <summary>
        /// The disposing connection is the participant's last and no result is open: if that
        /// connection is writable and the WAL has content, its idle checkpoint is due, whether or
        /// not this process committed (orchestrator decision, review r-linger-onp5 F2/F3).
        /// A connection that races in afterwards only makes that checkpoint redundant.
        /// </summary>
        internal bool IdleCheckpointDue { get { using (UninterruptedLock.Enter(_gate)) return _facades == 1 && _versions.Count == 0; } }

        /// <summary>
        /// The disposing writable connection is the participant's last writable one (review r-linger-onp5-round2
        /// G1): read-only connections of this process may remain, and they never write, so the step is due now.
        /// </summary>
        internal bool LastWritableFacade { get { using (UninterruptedLock.Enter(_gate)) return _writableFacades == 1; } }

        /// <summary>
        /// Another process is attached: a slot other than ours is marked ready and its owner
        /// holds the slot lock. This is attachment, not writer pressure: an attached process
        /// that asks for nothing counts, a request ticket or a queued local caller does not.
        /// Linger's "not alone" must not change when tenure policy does. A process that died
        /// attached has lost its lock (on Windows a moment after it exited); one still attaching
        /// has no ready slot yet but already holds DMS, so nothing can be truncated next to it
        /// either way.
        /// </summary>
        internal bool HasAttachedPeer() => this.AttachedPeer(inUseOnly: false);

        /// <summary>
        /// Another attached process (as <see cref="HasAttachedPeer"/>) is in use: its idle marker
        /// is zero. A peer that lingers, or whose close began from idle, has a non-zero marker
        /// (design 7.1) and holds no reader lease, writer tenure or core. The marker is trusted
        /// only for a slot that is Ready and whose lock is held (review r-linger-s3a F7): a slot
        /// that is not live keeps the value of its last drain until the next claim zeroes it.
        /// A build without linger never writes the marker, so its process always counts as in use.
        /// </summary>
        /// <remarks>
        /// A peer in use that has only read-only access and never asked for the writer
        /// (<see cref="SharedMemoryLayout.ReadOnlyAccess"/>) does not count either: it never writes,
        /// so it can never complete the data file, and a writable process that leaves next to it is
        /// the last writable leaver whose Dispose must (orchestrator decision after the phase 3
        /// integration review). Its reader leases still bound what the checkpoint may backfill.
        /// </remarks>
        internal bool HasPeerInUse() => this.AttachedPeer(inUseOnly: true);

        private bool AttachedPeer(bool inUseOnly)
        {
            var authority = Authority;
            for (var slot = 0; slot < authority.Header.Processes; slot++)
            {
                if (slot == authority.Slot) continue;
                var block = SharedMemoryLayout.Blocks + (long)slot * authority.Header.Stride;
                if (authority.Map.Load(block) != 1 || !authority.Locks.IsLive(slot)) continue;
                if (!inUseOnly) return true;
                if (authority.Map.Load(block + SharedMemoryLayout.IdleUntil) == 0 &&
                    authority.Map.Load(block + SharedMemoryLayout.ReadOnlyAccess) != 1 &&
                    authority.Map.Load(block + SharedMemoryLayout.Leaving) != 1) return true;
            }
            return false;
        }

        // This process's participant has only read-only access so far (SharedMemoryLayout.ReadOnlyAccess).
        private volatile bool _readOnlyAccess;

        /// <summary>After open: a participant opened read-only says so in its own process block.</summary>
        internal void PublishReadOnlyAccess()
        {
            if (!Settings.ReadOnly && !Settings.ReadOnlyStorage) return;
            try
            {
                if (Authority.Slot < 0) return;
                _readOnlyAccess = true;
                Authority.Map.Store(Authority.Block + SharedMemoryLayout.ReadOnlyAccess, 1);
            }
            catch (Exception) { /* A hint only: without it the process counts as a possible writer. */ }
        }

        /// <summary>
        /// Before a writable connection takes the writer tenure (a writable facade joined a participant
        /// opened read-only; read-only connections also queue for main and do not count): from now on
        /// this process may write, so a writable leaver elsewhere is no longer the last one.
        /// </summary>
        internal void WithdrawReadOnlyAccess()
        {
            if (!_readOnlyAccess) return;
            _readOnlyAccess = false;
            Authority.Map.Store(Authority.Block + SharedMemoryLayout.ReadOnlyAccess, 0);
        }

        /// <summary>A recovery owner is set or the structural fence is odd: content may need repair first.</summary>
        internal bool RecoveryPending
        {
            get
            {
                try
                {
                    var map = Authority.Map;
                    return map.Load(SharedMemoryLayout.RecoveryOwner) != 0 || (map.Load(SharedMemoryLayout.Control + 8) & 1) != 0;
                }
                catch (Exception) { return true; }
            }
        }

        // This process's last writable connection is leaving (SharedMemoryLayout.Leaving).
        private volatile bool _leaving;

        /// <summary>The last writable connection starts its idle step: from now on this process is not in use.</summary>
        internal void PublishLeaving()
        {
            try
            {
                if (Authority.Slot < 0) return;
                _leaving = true;
                Authority.Map.Store(Authority.Block + SharedMemoryLayout.Leaving, 1);
            }
            catch (Exception) { /* A hint only: without it the process counts as in use. */ }
        }

        /// <summary>Another connection of this process attached: it may write, so the process is in use again.</summary>
        internal void WithdrawLeaving()
        {
            if (!_leaving) return;
            _leaving = false;
            try { Authority.Map.Store(Authority.Block + SharedMemoryLayout.Leaving, 0); }
            catch (Exception) { /* The next claim zeroes the block. */ }
        }
        // Same-process exclusive openers wait this long for a close that began from idle.
#if DEBUG || TESTING
        internal static TimeSpan IdleCloseWait = TimeSpan.FromSeconds(5); // tests shorten the bound
#else
        internal static readonly TimeSpan IdleCloseWait = TimeSpan.FromSeconds(5);
#endif

        /// <summary>
        /// Release an idle participant synchronously. Without <paramref name="waitForClose"/> a
        /// close already running is waited for, bounded, only when it began from the idle
        /// state; any other close is not waited for, as before linger existed.
        /// <paramref name="known"/> is the caller's own validation of the stamp.
        /// Without <paramref name="waitForIdleClose"/> the caller holds a process-wide gate
        /// (native admission inside a Direct attach): the drain then waits for no other process,
        /// so it does not sweep either. That caller is about to take the files exclusively, in
        /// which case it recovers the WAL itself, or is refused because another process is
        /// attached, which then has the duty.
        /// </summary>
        /// <paramref name="idleCloseBound"/> (process exit): a close that began from idle is waited
        /// for at most this long, whatever <paramref name="waitForClose"/> says; any other close
        /// keeps the wait it had before linger.
        internal bool ReleaseIdle(bool waitForClose = true, SharedIdleMismatch? known = null, bool waitForIdleClose = true,
            TimeSpan? idleCloseBound = null)
        {
            SharedIdleStamp stamp;
            using (UninterruptedLock.Enter(_gate))
            {
                var deadline = Environment.TickCount64 + (long)(idleCloseBound ?? IdleCloseWait).TotalMilliseconds;
                while (_closing)
                {
                    if (_closeThread == Thread.CurrentThread)
                    {
                        if (!waitForClose) return false;
                        throw new InvalidOperationException("Recursive Shared participant release is unsupported.");
                    }
                    if (!waitForClose || (idleCloseBound.HasValue && _closeFromIdle))
                    {
                        var remaining = deadline - Environment.TickCount64;
                        if (!waitForIdleClose || !_closeFromIdle || remaining <= 0) return false;
                        Reachability.Sometimes("situation:linger-idle-close-waited");
                        Monitor.Wait(_gate, TimeSpan.FromMilliseconds(remaining));
                        continue;
                    }
                    Monitor.Wait(_gate);
                }
                if (!_idle) return false;
                stamp = this.BeginIdleClose();
            }
            this.CloseResources(this.Drain(stamp, known), stamp, sweepAllowed: waitForIdleClose);
            return true;
        }

        /// <summary>
        /// The ticker, with no gate held (design 5.3). Due at the deadline, or as soon as the
        /// content words (V, S, U, R) moved: another process committed, checkpointed or repaired,
        /// so this process no longer stays next to that writer and its drain finishes the other
        /// process's commits when it is alone (S3b). The writer epoch, the fence and a set writer
        /// owner are not triggers: a cold attach elsewhere moves them without changing content.
        /// The exclusive sequence moved (S4, design 7.4): an exclusive requester in another process
        /// waits for this one to leave; its drain opens no storage unless the content words moved
        /// too, and never sweeps. A due participant leaves the idle state here (T3) and its drain
        /// goes to the worker, never onto the timer thread.
        /// </summary>
        internal void TickIdle(long interval, long now)
        {
            SharedIdleStamp stamp;
            bool moved, requested;
            using (UninterruptedLock.Enter(_gate))
            {
                if (!_idle || _idleInterval != interval) return;
                // Five mapped loads under the gate, as at idle entry; no file I/O.
                moved = !this.Unchanged(_stamp);
                requested = this.ExclusiveRequested();
                if (!moved && !requested && now < _idleDeadline) return;
                stamp = this.BeginIdleClose();
                _requestedDrain = requested;
            }
            if (moved) Reachability.Sometimes("situation:linger-content-moved-drain");
            if (requested) Reachability.Sometimes("situation:linger-exclusive-request-drain");
            SharedIdleTicker.Queue(this, stamp, !moved && this.Unchanged(stamp));
        }

        // An exclusive requester incremented the sequence since this idle interval began. A map
        // that cannot be read counts as a request: the participant then leaves, as on any doubt.
        private bool ExclusiveRequested()
        {
            try { return Authority.Map.Load(SharedMemoryLayout.ExclusiveSequence) != _idleExclusive; }
            catch (Exception) { return true; }
        }

        /// <summary>
        /// The cap (design 5.4): this participant has been idle longest. Its drain always goes to
        /// the worker, on the unchanged lane when its stamp words still match. The caller is in
        /// another participant's last release, which can run under that participant's read-cache
        /// gate (a snapshot that expires releases its registration there), so draining here
        /// would run idle work under a read-cache gate (I11) and take a second participant's
        /// cache gate inside the first one's.
        /// </summary>
        /// <returns>False when the cap's entry is stale: this participant no longer has that idle interval.</returns>
        internal bool EvictForCap(long interval)
        {
            SharedIdleStamp stamp;
            using (UninterruptedLock.Enter(_gate))
            {
                if (!_idle || _idleInterval != interval) return false;
                stamp = this.BeginIdleClose();
            }
            Reachability.Sometimes("situation:linger-cap-evicted");
            SharedIdleTicker.Queue(this, stamp, this.Unchanged(stamp));
            return true;
        }

        /// <summary>A drain that began from idle (T3 already happened): validate, then close.</summary>
        internal void DrainQueued(SharedIdleStamp stamp)
        {
            bool requested;
            using (UninterruptedLock.Enter(_gate)) requested = _requestedDrain;
            this.CloseResources(this.Drain(stamp, null), stamp, sweepAllowed: !requested);
        }

        // The content words still match the stamp: the drain will open no storage (4.3).
        private bool Unchanged(SharedIdleStamp stamp)
        {
            try { return stamp != null && stamp.SameContent(Authority.Map); }
            catch (Exception) { return false; }
        }

        // The idle marker of this process's block (design 7.1). Only this process writes it.
        private void PublishIdleUntil(long value)
        {
            try
            {
                if (Authority.Slot < 0) return;
                Authority.Map.Store(Authority.Block + SharedMemoryLayout.IdleUntil, value == 0 ? 0 : Math.Max(1, value));
            }
            catch (Exception) { /* A marker only: a damaged map fails the close that follows. */ }
        }

        // Openers inspecting this idle participant (registry attach): its map, admission and stamp
        // stay valid until they finish, even when a drain began meanwhile.
        private int _inspecting;

        /// <summary>
        /// An opener begins to inspect this participant: only while it is idle. Until
        /// <see cref="EndInspection"/>, a close that begins (T3) waits before it releases anything.
        /// The inspector must not close the participant itself before it ends the inspection.
        /// </summary>
        internal bool TryBeginInspection()
        {
            using (UninterruptedLock.Enter(_gate))
            {
                if (!_idle) return false;
                _inspecting++;
                return true;
            }
        }

        internal void EndInspection()
        {
            using (UninterruptedLock.Enter(_gate)) if (--_inspecting == 0) Monitor.PulseAll(_gate);
        }

#if DEBUG || TESTING
        internal long IdleInterval { get { using (UninterruptedLock.Enter(_gate)) return _idle ? _idleInterval : 0; } }
        internal long IdleUntilWord => Authority.Map.Load(Authority.Block + SharedMemoryLayout.IdleUntil);
        internal long ExclusiveSequenceWord => Authority.Map.Load(SharedMemoryLayout.ExclusiveSequence);
#endif

        // Caller holds the gate and found the participant idle.
        private SharedIdleStamp BeginIdleClose()
        {
            var stamp = _stamp;
            _idle = false;
            _stamp = null;
            _requestedDrain = false;
            // T3 takes a parked connection out of its slot; the close disposes it first (T4).
            _evicted = this.TakeParkedLocked();
            SharedIdleTicker.LeaveForDrain(this);
            // T3: from now on the marker is the start of the drain, until the slot is cleared.
            this.PublishIdleUntil(SharedIdleTicker.Now);
            _references = 0;
            _closing = true;
            _closeFromIdle = true;
            return stamp;
        }

        /// <summary>
        /// How the drain of an idle participant closes (design v2.1 4.3). Unchanged files: no
        /// storage, the authority is retired under exclusive DMS. A coordinated writer changed
        /// content: the full final close. Files that are no longer the stamped ones are never
        /// opened, recovered, checkpointed or retired from here.
        /// </summary>
        private SharedIdleMismatch Drain(SharedIdleStamp stamp, SharedIdleMismatch? known)
        {
            // Runs after BeginIdleClose: whatever happens, CloseResources must follow.
            try { return known ?? stamp?.Validate(this) ?? SharedIdleMismatch.Foreign; }
            catch (Exception) { return SharedIdleMismatch.Foreign; }
        }

        /// <summary>
        /// Before reuse: the files at the path are still the stamped ones. No gate is held
        /// during the file reads; the caller serializes openers of this participant.
        /// </summary>
        internal SharedIdleMismatch ValidateIdle()
        {
            SharedIdleStamp stamp;
            using (UninterruptedLock.Enter(_gate))
            {
                if (!_idle) return SharedIdleMismatch.None;
                stamp = _stamp;
            }
            return stamp?.Validate(this) ?? SharedIdleMismatch.Foreign;
        }

        // Caller holds the gate and released the last reference.
        private bool TryEnterIdle(SharedIdleStamp stamp)
        {
            if (stamp == null || !stamp.StillQuiet(Authority.Map)) return false;
            var interval = ++_idleIntervals;
            var deadline = SharedIdleTicker.Now + Settings.SharedLingerMilliseconds;
            try { if (!SharedIdleTicker.Register(this, interval)) return false; }
            catch (Exception) { return false; }
            _references = 1;
            Interlocked.Exchange(ref ReadCache.LingerDeadline, Environment.TickCount64 + Settings.SharedLinger);
            _stamp = stamp;
            _idle = true;
            _committed = false;
            _optedOut = false;
            _idleInterval = interval;
            _idleDeadline = deadline;
            // Read afresh at every idle entry, also when the stamp is kept (design 3.3), and before
            // the marker says idle: a requester increments only after it saw the marker, so its
            // increment always comes after this read.
            try { _idleExclusive = Authority.Map.Load(SharedMemoryLayout.ExclusiveSequence); }
            catch (Exception) { _idleExclusive = long.MinValue; /* leaves at the first tick */ }
            this.PublishIdleUntil(deadline);
            // Idle: no coordination binding until it is used again (SharedMemoryAuthority.ReleaseBinding).
            Authority.ReleaseBinding();
            return true;
        }
    }
}
#endif
