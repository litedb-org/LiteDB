using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3213_SharedLostRelease;

/// <summary>
/// Repro of LiteDB issue #3213. A thread ends inside BeginTrans on a Shared connection while other
/// threads of that connection wait. A waiter that was late to clean up overwrote the release that
/// the next owner had posted: the native mutex then stayed held without an owner, for every process.
/// If it came slightly later, its own command was lost: only this connection then hangs.
///
/// The race is not forced, so several independent databases repeat it until one hangs or the time
/// is up. Exit 0 (bug reproduced): waiters never return, although the owner thread ended and nobody
/// else uses the file; the log names which of the two forms each lane shows. Exit 2 (fixed): no lane hung for
/// the whole time, enough owner exits were observed, and every file holds exactly its committed rows.
/// </summary>
internal static class Program
{
    private const int Fixed = 2, Lanes = 4, Waiters = 12, MinimumRounds = 200;
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(120);
    // A round takes milliseconds; the hang never ends.
    private static readonly TimeSpan Stuck = TimeSpan.FromSeconds(20);
    private static volatile bool _stop;

    private sealed class Lane
    {
        internal string File = "";
        internal int Rounds, OwnerExits;
        internal bool Hung;
        internal string Form = "none";
        internal Exception? Error;
    }

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var directory = Path.Combine(Path.GetTempPath(), "i3213-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        // Development prereleases refuse LiteDatabase until this risk is acknowledged; other builds lack it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        try
        {
            var clock = Stopwatch.StartNew();
            var lanes = Enumerable.Range(0, Lanes).Select(i => new Lane { File = Path.Combine(directory, i + ".db") }).ToArray();
            var threads = lanes.Select(lane => Start(() =>
            {
                try { Run(lane, clock); }
                catch (Exception ex) { lane.Error = ex; }
                finally { if (lane.Hung || lane.Error != null) _stop = true; }
            })).ToArray();
            foreach (var thread in threads) thread.Join();

            foreach (var lane in lanes)
                host.SendLog($"{Path.GetFileName(lane.File)}: {lane.Rounds} rounds, {lane.OwnerExits} reported owner exits, hang: {lane.Form}");
            var error = lanes.Select(x => x.Error).FirstOrDefault(x => x != null);
            if (error != null) throw new InvalidOperationException("A lane failed.", error);

            if (lanes.Any(x => x.Hung))
            {
                const string message = "PROVEN_HANG: callers of a Shared connection wait for good after a transaction owner thread ended.";
                Console.WriteLine(message);
                host.SendResult(true, message);
                return 0;
            }

            if (lanes.Any(x => x.Rounds < MinimumRounds || x.OwnerExits < x.Rounds / 2))
                throw new InvalidOperationException("Too few rounds or observed owner exits to call it fixed.");
            const string ok = "FIXED_VERIFIED: every waiter returned, and each file holds exactly its committed rows.";
            Console.WriteLine(ok);
            host.SendResult(false, ok);
            Directory.Delete(directory, true);
            return Fixed;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static LiteDatabase Open(string file) =>
        new LiteDatabase(new ConnectionString { Filename = file, Connection = ConnectionType.Shared });

    private static void Run(Lane lane, Stopwatch clock)
    {
        var db = Open(lane.File);
        db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 0 });
        while (!_stop && clock.Elapsed < Duration)
        {
            var round = ++lane.Rounds;
            var began = new ManualResetEventSlim();
            var end = new ManualResetEventSlim();
            Exception? failed = null;
            // Ends without Commit: its row must never appear.
            Start(() =>
            {
                try
                {
                    db.BeginTrans();
                    db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = -round });
                }
                catch (Exception ex) { failed = ex; }
                began.Set();
                end.Wait();
            });
            began.Wait();
            if (failed != null) throw new InvalidOperationException("The owner could not begin.", failed);

            var waiters = Enumerable.Range(0, Waiters).Select(_ => Start(() =>
            {
                try
                {
                    db.BeginTrans();
                    db.Rollback();
                }
                catch (LiteException ex) when (ex.Message.Contains("owner thread exited")) { Interlocked.Increment(ref lane.OwnerExits); }
                catch (Exception ex) { failed = ex; }
            })).ToArray();
            Thread.Sleep(5);
            end.Set();

            var waited = Stopwatch.StartNew();
            foreach (var waiter in waiters)
            {
                var left = Stuck - waited.Elapsed;
                if (waiter.Join(left > TimeSpan.Zero ? left : TimeSpan.Zero)) continue;
                lane.Form = ConfirmHang(lane.File, waiters);
                lane.Hung = true;
                return;
            }
            if (failed != null) throw new InvalidOperationException("A waiter failed.", failed);
            if (round % 50 == 0) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = round });
        }

        if (_stop) return;
        db.Dispose();
        using var cold = Open(lane.File);
        var ids = cold.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();
        if (!ids.SequenceEqual(Enumerable.Range(0, lane.Rounds / 50 + 1).Select(x => x * 50)))
            throw new InvalidOperationException("Unexpected rows: " + string.Join(",", ids));
    }

    /// <summary>Not only slow: the same callers are still stuck after a second, equal wait.</summary>
    private static string ConfirmHang(string file, Thread[] waiters)
    {
        var second = Start(() => { using var other = Open(file); other.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 }); });
        var blocked = !second.Join(Stuck);
        Thread.Sleep(blocked ? TimeSpan.Zero : Stuck);
        if (waiters.All(x => !x.IsAlive)) throw new InvalidOperationException("The waiters were only slow.");
        return blocked ? "mutex held without an owner, other connections are blocked too" : "only this connection";
    }

    private static Thread Start(Action action)
    {
        var thread = new Thread(() => action()) { IsBackground = true };
        thread.Start();
        return thread;
    }
}
