using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;

namespace LiteDB.Engine
{
    // Deletes, since this engine opened, that left a stored vector hidden and
    // could not re-link it. In memory only: nothing about it is persisted, and
    // it restarts at zero with every open. `$indexes` reports it per index.
    internal sealed class VectorRelinkFailures
    {
        private readonly ConcurrentDictionary<(string Collection, string Index), int> _counts =
            new ConcurrentDictionary<(string Collection, string Index), int>();

        internal void Add(string collection, string index) =>
            _counts.AddOrUpdate((collection, index), 1, (key, count) => count + 1);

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

        // A delete left a stored vector that bounded queries no longer return
        // and that no candidate could take a link to. The graph itself is
        // valid, so the index keeps answering from it.
        internal static void ReportHidden(string collection, string index)
        {
            Queue($"Vector index '{collection}.{index}' could not re-link a vector hidden by a delete; " +
                "bounded queries can omit it until Rebuild().");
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
