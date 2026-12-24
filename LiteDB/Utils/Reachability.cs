using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace LiteDB.Utils
{
    /// <summary>
    /// Reachability ("sometimes") markers: a situation a campaign must reach at least once.
    /// A marker counts its hits; it never changes behavior. Names are
    /// <c>&lt;family&gt;:&lt;name&gt;</c> (<c>fault-point</c>, <c>maintenance</c>, <c>refusal</c>,
    /// <c>api</c>, <c>situation</c>) and every literal name is registered in
    /// <c>.github/safety/markers.json</c>. Production builds remove the calls and their
    /// arguments: both methods are conditional on <c>DEBUG</c> or <c>TESTING</c>.
    /// </summary>
    internal static class Reachability
    {
#if DEBUG || TESTING
        /// <summary>
        /// A counter has 32 bits: a 32-bit process does not align one of 64, and an atomic increment across two
        /// cache lines is thousands of times slower on some processors.
        /// </summary>
        private static ConcurrentDictionary<string, int[]> _hits = NewCounters();

        /// <summary>
        /// Test observer: runs on the hitting thread after the hit is counted, for example to
        /// evaluate an invariant at every fault point. It must not throw or block.
        /// </summary>
        internal static Action<string> Observer;
#endif

        /// <summary>Count one occurrence of <paramref name="situation"/>.</summary>
        [Conditional("DEBUG"), Conditional("TESTING")]
        internal static void Sometimes(string situation)
        {
#if DEBUG || TESTING
            var counter = Volatile.Read(ref _hits).GetOrAdd(situation, _ => new int[1]);
            // A full counter keeps its maximum, because a marker that was hit must never read as not hit.
            if (Interlocked.Increment(ref counter[0]) < 0) Volatile.Write(ref counter[0], int.MaxValue);
            Volatile.Read(ref Observer)?.Invoke(situation);
#endif
        }

        /// <summary>
        /// The site of the registered fault hook <paramref name="name"/> executed, whether or
        /// not a test installed the hook. Counted as <c>fault-point:&lt;name&gt;</c>.
        /// </summary>
        [Conditional("DEBUG"), Conditional("TESTING")]
        internal static void FaultPoint(string name)
        {
#if DEBUG || TESTING
            Sometimes("fault-point:" + name);
#endif
        }

#if DEBUG || TESTING
        /// <summary>Hit counts since the last <see cref="Reset"/>, by marker name; at most <see cref="int.MaxValue"/>.</summary>
        internal static IDictionary<string, long> Snapshot()
        {
            var hits = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var pair in Volatile.Read(ref _hits))
            {
                var count = Volatile.Read(ref pair.Value[0]);
                hits[pair.Key] = count < 0 ? int.MaxValue : count; // negative while another thread corrects it
            }
            return hits;
        }

        internal static void Reset() => Volatile.Write(ref _hits, NewCounters());

        private static ConcurrentDictionary<string, int[]> NewCounters() =>
            new ConcurrentDictionary<string, int[]>(StringComparer.Ordinal);
#endif
    }
}
