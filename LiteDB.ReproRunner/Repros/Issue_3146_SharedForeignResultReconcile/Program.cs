using System;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB;
using LiteDB.Engine;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3146_SharedForeignResultReconcile;

/// <summary>
/// Phase-3 defect A (draft PR #3146), public API only, lease-file Shared. Another thread reads a
/// streamed result of the owner's explicit transaction and its ReadTransform stops the core. The
/// known-bad state ends the owner's transaction on that thread, where the owner's mutex recursion
/// cannot be returned, so it leaks and a peer facade's write blocks while the owner lives.
/// Exit 0 + LEAK_VERIFIED: the defect. Exit 2 + FIXED_VERIFIED: the peer writes, the owner's
/// Rollback rolls back nothing and the owner continues. Exit 1: anything else (harness failure).
/// </summary>
internal static class Program
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = Path.Combine(context.SharedDatabaseRoot ?? Path.GetTempPath(),
            "Issue_3146_SharedForeignResultReconcile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            // Published development packages require this acknowledgement; source may omit it.
            typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
                ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
            var leaked = Reproduce(Path.Combine(directory, "repro.db"));
            if (leaked)
            {
                Console.WriteLine("LEAK_VERIFIED: a peer write stayed blocked behind the owner's leaked transaction ownership");
                host.SendResult(true, "The owner's mutex recursion leaked after an off-thread read stopped the core.");
                return 0;
            }
            Console.WriteLine("FIXED_VERIFIED: the owner's transaction ended on its own thread and a peer wrote");
            host.SendResult(false, "The peer wrote; the owner's transaction ended once, on its own thread.");
            return 2;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static bool Reproduce(string path)
    {
        using (var seed = new LiteDatabase(new ConnectionString { Filename = path, Connection = ConnectionType.Direct }))
            seed.GetCollection("docs").Insert(Enumerable.Range(1, 160).Select(id =>
                new BsonDocument { ["_id"] = id, ["payload"] = new string('x', 1024) }));

        Thread? stopper = null;
        // One delegate: facades of one physical database use the same transform.
        Func<string, BsonValue, BsonValue> transform = (_, row) =>
        {
            if (ReferenceEquals(Thread.CurrentThread, Volatile.Read(ref stopper))) throw new IOException("read stopped the core");
            return row;
        };
        var settings = new EngineSettings { Filename = path, SharedOneFile = false, ReadTransform = transform };
        var owner = new SharedEngine(settings);
        if (!owner.BeginTrans()) throw new InvalidOperationException("BeginTrans did not start a transaction");
        owner.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
        var reader = owner.Query("docs", new Query());
        if (!(reader is SharedDataReader) || !reader.Read()) throw new InvalidOperationException("The result must stream");

        Exception? read = null;
        var thread = new Thread(() => { try { reader.Read(); } catch (Exception ex) { read = ex; } }) { IsBackground = true };
        Volatile.Write(ref stopper, thread);
        thread.Start();
        if (!thread.Join(Wait)) throw new InvalidOperationException("The off-thread read hung");
        if (!(read is IOException)) throw new InvalidOperationException("The off-thread read did not stop the core: " + read);

        // The owner completes; either version may report the discarded transaction.
        try { Console.WriteLine("owner rollback: " + owner.Rollback()); }
        catch (Exception ex) { Console.WriteLine("owner rollback threw " + ex.GetType().Name + ": " + ex.Message); }
        reader.Dispose();

        var peer = new SharedEngine(settings);
        Exception? write = null;
        var writer = new Thread(() =>
        {
            try { peer.Insert("peer", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32); }
            catch (Exception ex) { write = ex; }
        }) { IsBackground = true };
        writer.Start();
        // The known-bad owner (this thread) keeps the leaked recursion until the process exits.
        if (!writer.Join(Wait)) return true;
        if (write != null) throw new InvalidOperationException("The peer write failed", write);

        if (!owner.BeginTrans()) throw new InvalidOperationException("The owner cannot begin again");
        owner.Insert("other", new[] { new BsonDocument { ["_id"] = 3 } }, BsonAutoId.Int32);
        if (!owner.Commit()) throw new InvalidOperationException("The owner cannot commit again");
        peer.Dispose();
        owner.Dispose();
        using var check = new LiteDatabase(new ConnectionString { Filename = path, Connection = ConnectionType.Direct });
        var other = check.GetCollection("other").FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();
        if (!other.SequenceEqual(new[] { 3 }) || check.GetCollection("peer").Count() != 1 || check.GetCollection("docs").Count() != 160)
            throw new InvalidOperationException("Unexpected final content: other=" + string.Join(",", other));
        return false;
    }
}
