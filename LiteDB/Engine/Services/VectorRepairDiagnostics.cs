using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace LiteDB.Engine
{
    // Vectors that committed deletes left hidden and could not re-link, since
    // this engine opened. In memory only: nothing about it is persisted, and it
    // restarts at zero with every open. `$indexes` reports it per index.
    // A transaction collects its own in TransactionPages; rollback discards them.
    internal sealed class VectorRelinkFailures
    {
        private readonly ConcurrentDictionary<(string Collection, string Index), int> _counts =
            new ConcurrentDictionary<(string Collection, string Index), int>();

        // Called once, after the transaction is committed: one count and one
        // trace warning per index, however many deletes it contained.
        internal void Publish(Dictionary<(string Collection, string Index), int> committed)
        {
            foreach (var pair in committed)
            {
                _counts.AddOrUpdate(pair.Key, pair.Value, (key, count) => count + pair.Value);
                VectorRepairDiagnostics.ReportHidden(pair.Key.Collection, pair.Key.Index, pair.Value);
            }
        }

        internal int Get(string collection, string index) =>
            _counts.TryGetValue((collection, index), out var count) ? count : 0;
    }

    internal static class VectorRepairDiagnostics
    {
        internal static void Report(string collection, string index, int budget)
        {
            Queue($"Vector index '{collection}.{index}' repair deferred (base budget {budget}); " +
                "queries use exact document scans until repaired.");
        }

        // A committed transaction left stored vectors that bounded queries no
        // longer return and that no candidate could take a link to. The graph
        // itself is valid, so the index keeps answering from it.
        internal static void ReportHidden(string collection, string index, int vectors)
        {
            Queue($"Vector index '{collection}.{index}' could not re-link {vectors} vector(s) hidden by deletes " +
                "in one transaction; bounded queries can omit them until Rebuild().");
        }

        private static void Queue(string message)
        {
            // Trace listeners are application callbacks: never invoke them inline
            // while a document and its graph are between mutation boundaries.
            // Only an immutable message crosses threads, without writer context.
            try
            {
                ThreadPool.UnsafeQueueUserWorkItem(Write, message);
            }
            catch { }
        }

        private static void Write(object state)
        {
            // Diagnostics and application listener failures cannot abort writes
            // or escape as unhandled exceptions on a ThreadPool worker.
            try { Trace.TraceWarning((string)state); }
            catch { }
        }
    }
}
