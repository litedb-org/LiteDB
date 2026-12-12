using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB;
using LiteDB.Engine;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3135_OffThreadCursorRemoval;

/// <summary>
/// Since #3135 the Shared cleanup worker disposes an abandoned transaction cursor on its own
/// thread. This proof drives the same cross-thread disposal through the public engine API:
/// the transaction's thread keeps opening cursors while a second thread disposes them. The
/// known-bad dev commit corrupts the transaction's open-cursor list (an exception, a wrong
/// $open_cursors answer or a refused Commit; exit 0). The fix keeps the list exact (exit 1).
/// Any other outcome exits 2.
/// </summary>
internal static class Program
{
    private const int Rounds = 20;
    private const int CursorsPerRound = 20000;

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        try
        {
            var outcome = Reproduce();
            Console.WriteLine(outcome);
            var reproduced = outcome.StartsWith("REPRODUCED", StringComparison.Ordinal);
            host.SendResult(reproduced, outcome);
            return reproduced ? 0 : outcome.StartsWith("FIXED", StringComparison.Ordinal) ? 1 : 2;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 2;
        }
    }

    private static string Reproduce()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var failure = Round();
            // An unmet precondition (a stuck disposer, an empty query) is not a reproduction.
            if (failure != null && failure.StartsWith("UNEXPECTED", StringComparison.Ordinal)) return failure;
            if (failure != null) return $"REPRODUCED: round {round + 1}: {failure}";
        }
        return $"FIXED: {Rounds} rounds of {CursorsPerRound} cursors disposed on another thread kept the open-cursor list exact";
    }

    private static string Round()
    {
        using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
        engine.Insert("docs", Enumerable.Range(1, 4).Select(id => new BsonDocument { ["_id"] = id }), BsonAutoId.Int32);
        if (!engine.BeginTrans()) return "UNEXPECTED: no transaction";
        var opened = new BlockingCollection<IBsonDataReader>();
        Exception disposal = null;
        var disposer = new Thread(() =>
        {
            try { foreach (var reader in opened.GetConsumingEnumerable()) reader.Dispose(); }
            catch (Exception error) { disposal = error; }
        }) { IsBackground = true };
        disposer.Start();
        try
        {
            for (var i = 0; i < CursorsPerRound && Volatile.Read(ref disposal) == null; i++)
            {
                var reader = engine.Query("docs", new Query());
                if (!reader.Read()) return "UNEXPECTED: empty query";
                opened.Add(reader);
            }
        }
        catch (Exception error) when (error is NullReferenceException || error is InvalidOperationException ||
            error is ArgumentException || error is IndexOutOfRangeException)
        {
            return "opening a cursor threw " + error.GetType().Name;
        }
        finally { opened.CompleteAdding(); }
        if (!disposer.Join(TimeSpan.FromMinutes(1))) return "UNEXPECTED: disposer did not finish";
        if (disposal != null) return "disposing a cursor threw " + disposal.GetType().Name;
        try
        {
            var open = 0;
            using (var cursors = engine.Query("$open_cursors", new Query()))
                while (cursors.Read()) open++;
            if (open != 1) return $"$open_cursors lists {open} cursors after all but itself were disposed";
            engine.Commit();
        }
        catch (Exception error) when (error is NullReferenceException || error is LiteException ||
            error is InvalidOperationException || error is ArgumentException)
        {
            return "the transaction's own thread failed: " + error.GetType().Name + ": " + error.Message;
        }
        return null;
    }
}
