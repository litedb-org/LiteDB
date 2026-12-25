using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3202_SystemCollectionStopsEngine;

/// <summary>
/// One thread runs ordinary transactions, another queries $transactions. The known-bad engine takes a
/// transaction that just ended for a damaged file: it stops and marks the file (exit 0). The fix answers
/// every query and leaves the file unmarked (exit 10, required by repro.json). Any other outcome exits 2.
/// </summary>
internal static class Program
{
    // Header byte that requests a rebuild on the next open with "Auto-Rebuild=true".
    private const int InvalidDatafileState = 191;
    private const int Collections = 40;
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(15);

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        // A development prerelease build refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
        var context = ReproContext.FromEnvironment();
        var root = string.IsNullOrEmpty(context.SharedDatabaseRoot) ? Path.GetTempPath() : context.SharedDatabaseRoot;
        var directory = Path.Combine(root, "lr3202-" + Guid.NewGuid().ToString("N").Substring(0, 12));
        Directory.CreateDirectory(directory);

        try
        {
            var outcome = Reproduce(Path.Combine(directory, "r.db"));
            Console.WriteLine(outcome);
            var reproduced = outcome.StartsWith("REPRODUCED", StringComparison.Ordinal);
            host.SendResult(reproduced, outcome);
            return reproduced ? 0 : outcome.StartsWith("FIXED", StringComparison.Ordinal) ? 10 : 2;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 2;
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static string Reproduce(string path)
    {
        Exception? stopped = null;
        Exception? writerError = null;
        var queries = 0;
        var overlapping = 0;
        var failedAlone = 0;
        var transactions = 0;
        var watch = new Stopwatch();

        using (var db = new LiteDatabase(path))
        {
            for (var i = 0; i < Collections; i++) db.GetCollection("c" + i).Insert(new BsonDocument { ["_id"] = 1 });
            db.Checkpoint();

            var stop = 0;
            var user = new Thread(() =>
            {
                try
                {
                    while (Volatile.Read(ref stop) == 0)
                    {
                        // Many snapshots end with this transaction, which widens the moment to hit.
                        db.BeginTrans();
                        for (var i = 1; i < Collections; i++) db.GetCollection("c" + i).FindById(1);
                        db.GetCollection("c0").Update(new BsonDocument { ["_id"] = 1, ["n"] = transactions });
                        db.Commit();
                        Interlocked.Increment(ref transactions);
                    }
                }
                catch (Exception error)
                {
                    // Never let it end the process: an engine that a query stopped also fails this thread, even
                    // after "stop" is set. The main thread judges it after Join.
                    writerError = error;
                }
            });
            user.Start();
            watch.Start();

            while (stopped == null && user.IsAlive && watch.Elapsed < Duration)
            {
                queries++;
                try
                {
                    var rows = db.Execute("SELECT $ FROM $transactions").ToList();
                    if (rows.Any(x => x["threadID"].AsInt32 == user.ManagedThreadId)) overlapping++;
                }
                catch (LiteException error) { stopped = error; }
                catch (Exception error) when (error is InvalidOperationException || error is NullReferenceException) { failedAlone++; }
            }

            Volatile.Write(ref stop, 1);
            user.Join();
            watch.Stop();

            // The engine that stopped reports why; a healthy one still takes a write. The writer only reads this
            // collection, so a transaction it left open does not block the write.
            if (stopped == null)
            {
                try { db.GetCollection("c1").Upsert(new BsonDocument { ["_id"] = 2 }); }
                catch (LiteException error) { stopped = error; }
            }
        }

        var marked = ReadByte(path, InvalidDatafileState) != 0;
        var seen = $"{queries} queries ({overlapping} saw a transaction of the other thread) beside {transactions} transactions in {watch.ElapsedMilliseconds} ms";

        if (stopped != null && marked) return $"REPRODUCED: engine stopped and file marked as damaged after {seen}: {stopped.Message}";
        if (stopped != null || marked) return $"UNEXPECTED: stopped: {stopped?.Message ?? "no"}, marked: {marked}, after {seen}";
        if (writerError != null) return $"UNEXPECTED: the writer failed on a running engine after {seen}: {writerError}";
        if (failedAlone > 0) return $"UNEXPECTED: {failedAlone} queries failed on their own in {seen}";
        if (transactions < 100 || overlapping < 100) return $"INCONCLUSIVE: too little overlap, only {seen}";
        return $"FIXED: {seen}, engine running and file unmarked";
    }

    private static int ReadByte(string path, int position)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        file.Position = position;
        return file.ReadByte();
    }
}
