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
        private Timer _lingerTimer;
        private bool _idle;
        // Set only while idle: the clean state the interval started from.
        private SharedIdleStamp _stamp;
        // The running close began from the idle state (expiry or explicit release).
        private bool _closeFromIdle;
        private Thread _closeThread;
        // This process published a commit since the participant last became active.
        private volatile bool _committed;
        /// <summary>
        /// Why the last connection's idle checkpoint was not attempted although it was due: one
        /// of <see cref="SharedIdleSkip"/>, "no-tenure", or <see cref="IdleFailed"/> after its
        /// failure was reported. Null when it ran, was not due, or found CHECKPOINT = 0 (the
        /// final close finds that itself). Read once, by the close.
        /// </summary>
        internal volatile string IdleDecision;
        internal const string IdleNoTenure = "no-tenure", IdleFailed = "failed";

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
                var log = new System.IO.FileInfo(FileHelper.GetLogFile(Settings.Filename));
                if (!log.Exists || log.Length == 0) return;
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
            var readOnly = Settings.ReadOnly || Settings.ReadOnlyStorage;
            if (close == SharedFinalCloseResult.NotAlone)
            {
                // The sweep ran alone, so this process was the last to leave after all, and its own
                // cold close left content: report why, whoever committed it. What the idle step
                // decided before is not the reason.
                if (sweep == SharedLogSweep.Result.Swept) return left;
                // Someone else is attached. Only a process whose own commits are in the WAL reports
                // (a participant that cannot write has no sweep result to report).
                if (!_committed) return null;
                switch (sweep)
                {
                    case SharedLogSweep.Result.Timeout: return SharedIdleSkip.SweepTimeout;
                    case SharedLogSweep.Result.Declined: return SharedIdleSkip.FinalCloseDeclined;
                    case SharedLogSweep.Result.Peer:
                        return decision == IdleNoTenure ? SharedIdleSkip.NoTenureNotAlone : decision ?? SharedIdleSkip.SweepOwnedByOther;
                    default: return null;
                }
            }
            // Alone: the last to leave. The caller reports only if the WAL still has content, and
            // then it is never silent: disabled by the user, or a close that did not empty it.
            if (readOnly) return SharedIdleSkip.ReadOnlyLastLeaver;
            return close == SharedFinalCloseResult.CheckpointDisabled ? SharedIdleSkip.CheckpointDisabled : SharedIdleSkip.FinalCloseDeclined;
        }
        internal bool Idle { get { lock (_gate) return _idle; } }

        /// <summary>
        /// The sweep's cold participant: release its only reference and hand the outcome of its
        /// final close to the sweep, which is the one that reports. Never lingers, never sweeps.
        /// </summary>
        internal void ReleaseCold(Action<SharedFinalCloseResult, Exception> observe)
        {
            lock (_gate)
            {
                if (--_references != 0) throw new InvalidOperationException("The sweep's cold participant is still referenced.");
                _closing = true;
                _closeFromIdle = false;
            }
            this.CloseResources(drain: null, stamp: null, sweepAllowed: false, observe: observe);
        }

        /// <summary>
        /// The disposing connection is the participant's last, no result is open, and this
        /// process committed since the participant became active: its idle checkpoint is due.
        /// A connection that races in afterwards only makes that checkpoint redundant.
        /// </summary>
        internal bool IdleCheckpointDue { get { lock (_gate) return _facades == 1 && _versions.Count == 0 && _committed; } }

        /// <summary>
        /// Another process is attached: a slot other than ours is marked ready and its owner
        /// holds the slot lock. This is attachment, not writer pressure: an attached process
        /// that asks for nothing counts, a request ticket or a queued local caller does not.
        /// Linger's "not alone" must not change when tenure policy does. A process that died
        /// attached has lost its lock (on Windows a moment after it exited); one still attaching
        /// has no ready slot yet but already holds DMS, so nothing can be truncated next to it
        /// either way.
        /// </summary>
        internal bool HasAttachedPeer()
        {
            var authority = Authority;
            for (var slot = 0; slot < authority.Header.Processes; slot++)
            {
                if (slot == authority.Slot) continue;
                if (authority.Map.Load(SharedMemoryLayout.Blocks + (long)slot * authority.Header.Stride) == 1 &&
                    authority.Locks.IsLive(slot)) return true;
            }
            return false;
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
        internal bool ReleaseIdle(bool waitForClose = true, SharedIdleMismatch? known = null, bool waitForIdleClose = true)
        {
            SharedIdleStamp stamp;
            lock (_gate)
            {
                var deadline = Environment.TickCount64 + (long)IdleCloseWait.TotalMilliseconds;
                while (_closing)
                {
                    if (_closeThread == Thread.CurrentThread)
                    {
                        if (!waitForClose) return false;
                        throw new InvalidOperationException("Recursive Shared participant release is unsupported.");
                    }
                    if (!waitForClose)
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

        private void ExpireIdle(object timer)
        {
            try
            {
                SharedIdleStamp stamp;
                lock (_gate)
                {
                    // Identity fences a queued callback from a cancelled interval.
                    if (!_idle || !ReferenceEquals(_lingerTimer, timer)) return;
                    stamp = this.BeginIdleClose();
                }
                this.CloseResources(this.Drain(stamp, null), stamp);
            }
            catch (Exception) { /* Preserve existing final-close fences; never escape a timer. */ }
        }

        // Caller holds the gate and found the participant idle.
        private SharedIdleStamp BeginIdleClose()
        {
            var stamp = _stamp;
            _idle = false;
            _stamp = null;
            _lingerTimer?.Dispose();
            _lingerTimer = null;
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
            lock (_gate)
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
            Timer timer = null;
            try
            {
                timer = SharedBackground.CreateTimer(_ => ExpireIdle(timer), null,
                    Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _lingerTimer = timer;
                timer.Change(Settings.SharedLingerMilliseconds, Timeout.Infinite);
                _references = 1;
                Interlocked.Exchange(ref ReadCache.LingerDeadline, Environment.TickCount64 + Settings.SharedLinger);
                _stamp = stamp;
                _idle = true;
                _committed = false;
                return true;
            }
            catch
            {
                timer?.Dispose();
                _lingerTimer = null;
                return false;
            }
        }
    }
}
#endif
