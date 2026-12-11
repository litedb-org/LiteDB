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
        /// </summary>
        private int[] DrainLeases(int[] shared, Func<int[]> scan)
        {
            var deadline = DrainMilliseconds(_disk.GetFileLength(FileOrigin.Log), this.CheckpointThreshold());
#if DEBUG || TESTING
            deadline = _disk.DrainOverride ?? deadline;
#endif
            var waited = Stopwatch.StartNew();
            var probeStart = LiteDB.Utils.TenureProbe.Now();
            while (shared != null && shared.Length != 0 && waited.ElapsedMilliseconds < deadline)
            {
                _disk.CheckpointStage("drain-wait");
                if (waited.ElapsedMilliseconds < DRAIN_SPIN_MILLISECONDS) Thread.Yield();
                else Thread.Sleep(1);
                shared = scan();
            }
            LiteDB.Utils.TenureProbe.Time(shared != null && shared.Length == 0 ? "ckpt.drain.emptied" : "ckpt.drain.gave-up", probeStart);
            return shared;
        }
    }
}
