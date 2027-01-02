using System;
using System.Diagnostics;
using System.Threading;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class WalIndexService
    {
        // One-file Shared, checkpoint next to attached processes. The structural fence is open
        // and the main mutex is held: no reader of any process can publish a new lease, so the
        // leases a scan shows can only end. Short reads that overlap without a gap therefore do
        // not keep the WAL forever; a lease that outlives the deadline still does.
        internal const int MIN_DRAIN_MILLISECONDS = 10;
        internal const int MAX_DRAIN_MILLISECONDS = 250;
        private const int DRAIN_SPIN_MILLISECONDS = 2;

        /// <summary>
        /// How long a waiting checkpoint attempt holds the fence for visible reader leases to end.
        /// New reads of every process queue for the main mutex meanwhile, so the wait is short while
        /// the WAL is near its threshold and grows with the square of the WAL's size in thresholds.
        /// </summary>
        internal static int DrainMilliseconds(long walBytes, long thresholdBytes)
        {
            var multiple = thresholdBytes <= 0 ? 1 : Math.Max(1, walBytes / thresholdBytes);
            if (multiple >= 8) return MAX_DRAIN_MILLISECONDS;
            return (int)Math.Max(MIN_DRAIN_MILLISECONDS, Math.Min(MAX_DRAIN_MILLISECONDS, 4 * multiple * multiple));
        }

        /// <summary>The CHECKPOINT pragma in bytes of logical WAL, or 0 when it is not known here.</summary>
        private long CheckpointThreshold() =>
            (_getCommitLock() as HeaderPage)?.Pragmas.Checkpoint * (long)PAGE_SIZE ?? 0;

        /// <summary>
        /// Repeat the lease scan under the caller's fence until it is empty or the deadline has
        /// passed. Returns the last scan: empty, still leased, or null when it became unreadable.
        /// An interrupt ends the wait early: the checkpoint goes on with the leases it saw last.
        /// </summary>
        private int[] DrainLeases(int[] shared, Func<int[]> scan)
        {
            var deadline = DrainMilliseconds(_disk.GetFileLength(FileOrigin.Log), this.CheckpointThreshold());
#if DEBUG || TESTING
            deadline = _disk.DrainOverride ?? deadline;
#endif
            var waited = Stopwatch.StartNew();
            while (shared != null && shared.Length != 0 && waited.ElapsedMilliseconds < deadline)
            {
                _disk.CheckpointStage("drain-wait");
                if (waited.ElapsedMilliseconds < DRAIN_SPIN_MILLISECONDS) Thread.Yield();
                else
                {
                    try { Thread.Sleep(1); }
                    catch (ThreadInterruptedException)
                    {
                        Thread.CurrentThread.Interrupt();
                        break;
                    }
                }
                shared = scan();
            }
            return shared;
        }

        /// <summary>
        /// Whether a drain would change nothing because another connection may read the WAL: it is
        /// not empty and a shared reader holds a snapshot, or the registry cannot be inspected.
        /// Open readers get as long to finish as <paramref name="wait"/> says (null: one whole wait),
        /// within what is left of the call's TIMEOUT. The caller holds the main mutex and the
        /// structural fence, so no new lease is accepted and the readers seen here can only end;
        /// ending takes no lock the caller holds, but a reader that needs a second read first does.
        /// A reader that the calling thread itself holds open costs the whole wait: any thread may
        /// finish a result, so the thread that opened it does not tell who will.
        /// </summary>
        public bool DrainBlocked(bool soleParticipant = false, ConversionWait wait = null)
        {
            if (_disk.GetFileLength(FileOrigin.Log) == 0) return false;
            var hold = wait?.Hold ?? ConversionWait.TOTAL_MILLISECONDS;
            // A connection does not know the TIMEOUT of a database before it has opened it once.
            var timeout = (_getCommitLock() as HeaderPage)?.Pragmas.Timeout ?? TimeSpan.MaxValue;
            var waited = Stopwatch.StartNew();
            using var own = TransactionWaitBudget.Of(_locker.BudgetKey);
            while (true)
            {
                // Unknown can be a lease that is just being released: look again as well.
                var shared = this.SharedReaders(soleParticipant);
                if (shared != null && shared.Length == 0) return false;
                var elapsed = waited.ElapsedMilliseconds;
                var budget = TransactionWaitBudget.Remaining(TimeSpan.MaxValue, timeout);
                if (budget <= TimeSpan.Zero) wait?.Exhaust();
                if (elapsed >= hold || budget <= TimeSpan.Zero) return true;
                _disk.CheckpointStage("conversion-wait");
                TransactionWaitBudget.Block(() => Thread.Sleep((int)Math.Min(hold - elapsed, elapsed < 20 ? 1 : 10)));
            }
        }
    }
}
