using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace LiteDB.Utils
{
    // Scratch-branch instrumentation for step p3-tenure-pressure. Never merged.
    // Counters and accumulated Stopwatch time per named site; LITEDB_PROBE selects experimental variants:
    //   requests-only      an attached live peer is pressure only while it publishes a writer request
    //   budget-from-ready  the tenure budget starts when the reopened core is ready, not at mutex acquisition
    //   ms=<n>, tx=<n>     tenure budgets (default 1 ms, 8 operations)
    //   skip-recovery-sync sizes a "clean, durable handoff" record: the tenure reopen skips SyncSharedRecovery.
    //                      UNSAFE as written (no proof the previous tenure synced); measurement only.
    internal static class TenureProbe
    {
        private sealed class Cell { public long Count; public long Ticks; }
        private static readonly ConcurrentDictionary<string, Cell> Cells = new ConcurrentDictionary<string, Cell>();
        internal static readonly string Mode = Environment.GetEnvironmentVariable("LITEDB_PROBE") ?? "";
        internal static readonly bool RequestsOnly = Has("requests-only");
        internal static readonly bool BudgetFromReady = Has("budget-from-ready");
        internal static readonly bool SkipRecoverySync = Has("skip-recovery-sync");
        internal static readonly int MillisecondBudget = Number("ms", 1);
        internal static readonly int TransactionBudget = Number("tx", 8);

        private static bool Has(string flag) => ("," + Mode + ",").Contains("," + flag + ",");
        private static int Number(string key, int fallback)
        {
            foreach (var part in Mode.Split(','))
                if (part.StartsWith(key + "=")) return int.Parse(part.Substring(key.Length + 1));
            return fallback;
        }

        internal static long Now() => Stopwatch.GetTimestamp();
        internal static void Hit(string name, long count = 1) =>
            Interlocked.Add(ref Cells.GetOrAdd(name, _ => new Cell()).Count, count);
        internal static void Time(string name, long start) => Add(name, Stopwatch.GetTimestamp() - start);
        internal static void Add(string name, long ticks)
        {
            var cell = Cells.GetOrAdd(name, _ => new Cell());
            Interlocked.Increment(ref cell.Count);
            Interlocked.Add(ref cell.Ticks, ticks);
        }

        public static void Reset() => Cells.Clear();

        /// <summary>name -> [count, total milliseconds]</summary>
        public static Dictionary<string, double[]> Snapshot()
        {
            var result = new Dictionary<string, double[]>();
            foreach (var pair in Cells)
                result[pair.Key] = new[] { (double)Interlocked.Read(ref pair.Value.Count),
                    Interlocked.Read(ref pair.Value.Ticks) * 1000.0 / Stopwatch.Frequency };
            return result;
        }
    }
}
