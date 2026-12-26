using System.Collections.Concurrent;
using System.Collections.Generic;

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
            EngineDiagnostics.Warn($"Vector index '{collection}.{index}' repair deferred (base budget {budget}); " +
                "queries use exact document scans until repaired.");
        }

        // A committed transaction left stored vectors that bounded queries no
        // longer return and that no candidate could take a link to. The graph
        // itself is valid, so the index keeps answering from it.
        internal static void ReportHidden(string collection, string index, int vectors)
        {
            EngineDiagnostics.Warn($"Vector index '{collection}.{index}' could not re-link {vectors} vector(s) hidden by deletes " +
                "in one transaction; bounded queries can omit them until Rebuild().");
        }
    }
}
