using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace LiteDB.Utils
{
    // Scratch-branch instrumentation for step p3-wal-truncate. Never merged.
    // Counters and accumulated Stopwatch time per named site; LITEDB_PROBE selects prototypes:
    //   truncate-with-peers  the WAL truncation proceeds under the lease scan and the structural fence
    //                        when the exclusive DMS conversion is refused (bootstrap still required).
    //                        Prototype of the design under study; not reviewed for safety.
    //   backoff-refused      a commit skips the checkpoint attempt after truncation was refused by the
    //                        gate, until the next rationed waiting attempt.
    internal static class TenureProbe
    {
        private sealed class Cell { public long Count; public long Ticks; }
        private static readonly ConcurrentDictionary<string, Cell> Cells = new ConcurrentDictionary<string, Cell>();
        internal static readonly string Mode = Environment.GetEnvironmentVariable("LITEDB_PROBE") ?? "";
        internal static readonly bool TruncateWithPeers = Has("truncate-with-peers");
        internal static readonly bool BackoffRefused = Has("backoff-refused");

        private static bool Has(string flag) => ("," + Mode + ",").Contains("," + flag + ",");

        internal static long Now() => Stopwatch.GetTimestamp();
        internal static void Hit(string name, long count = 1) =>
            Interlocked.Add(ref Cells.GetOrAdd(name, _ => new Cell()).Count, count);
        internal static void Time(string name, long start)
        {
            var cell = Cells.GetOrAdd(name, _ => new Cell());
            Interlocked.Increment(ref cell.Count);
            Interlocked.Add(ref cell.Ticks, Stopwatch.GetTimestamp() - start);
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
