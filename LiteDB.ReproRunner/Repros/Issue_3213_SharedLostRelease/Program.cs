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
/// is up. Exit 0 (bug reproduced): the owner thread ended, no waiter owns the connection, and none of
/// them returns while a healthy database does the same work; the log names which of the two forms each
/// lane shows. Slow waiters are waited for. Exit 2 (fixed): no lane hung for the whole time, enough
/// owner exits were observed, and every file holds exactly its committed rows. Anything else is exit 1.
/// </summary>
internal static class Program
{
    private const int Fixed = 2, Lanes = 4, Waiters = 12, MinimumRounds = 200;
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(120);
    // A round takes milliseconds; the hang never ends. Counted anew whenever a waiter returns.
    private static readonly TimeSpan Stuck = TimeSpan.FromSeconds(20);
    private static volatile bool _stop;

    private sealed class Lane
    {
        internal string File = "";
        internal int Rounds, OwnerExits, Admitted;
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

    /// <summary>
    /// The defect is in the owner of the Shared mutex, which holds a transaction only in the lease-file
    /// protocol. Builds whose Shared default is one-file coordination select that protocol only with
    /// "shared one file=false"; the known-bad package has no one-file protocol and ignores the key.
    /// </summary>
    private static LiteDatabase Open(string file) =>
        new LiteDatabase(new ConnectionString("connection=shared;shared one file=false") { Filename = file });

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
            var owner = Start(() =>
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

            var returned = new SemaphoreSlim(0);
            for (var i = 0; i < Waiters; i++) Start(() =>
            {
                var admitted = 0;
                try
                {
                    db.BeginTrans();
                    Interlocked.Add(ref lane.Admitted, admitted = 1);
                    db.Rollback();
                }
                catch (LiteException ex) when (ex.Message.Contains("owner thread exited")) { Interlocked.Increment(ref lane.OwnerExits); }
                catch (Exception ex) { failed = ex; }
                finally
                {
                    // In this order a waiter that is done is seen as admitted or as returned.
                    returned.Release();
                    Interlocked.Add(ref lane.Admitted, -admitted);
                }
            });
            Thread.Sleep(5);
            end.Set();
            // Waiting for a live owner is correct, so it would prove nothing.
            if (!owner.Join(Stuck)) throw new InvalidOperationException("The owner thread did not end.");

            for (var i = 0; i < Waiters; i++)
            {
                while (!returned.Wait(Stuck))
                {
                    var form = ConfirmHang(lane, returned);
                    if (failed != null) throw new InvalidOperationException("A waiter failed.", failed);
                    if (form == null) continue;
                    lane.Form = form;
                    lane.Hung = true;
                    return;
                }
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

    /// <summary>
    /// Waits as long again. Returns null if the connection still works: a waiter returned, or one owns
    /// the connection and the others rightly wait for it. A machine on which a healthy database cannot
    /// do the waiters' work in that time proves nothing either.
    /// </summary>
    private static string? ConfirmHang(Lane lane, SemaphoreSlim returned)
    {
        var second = Start(() => { using var other = Open(lane.File); other.GetCollection("other").Insert(new BsonDocument()); });
        var healthy = Start(() =>
        {
            using var control = Open(lane.File + "-" + Guid.NewGuid().ToString("N") + ".control");
            for (var i = 0; i < Waiters; i++)
            {
                control.BeginTrans();
                control.Rollback();
            }
        });
        if (returned.AvailableWaitHandle.WaitOne(Stuck) || Volatile.Read(ref lane.Admitted) != 0 || returned.CurrentCount != 0) return null;
        if (healthy.IsAlive) throw new InvalidOperationException("The machine is too slow to tell a hang.");
        return second.IsAlive ? "mutex held without an owner, other connections are blocked too" : "only this connection";
    }

    private static Thread Start(Action action)
    {
        var thread = new Thread(() => action()) { IsBackground = true };
        thread.Start();
        return thread;
    }
}
