using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB;
using LiteDB.Engine;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace CoordinatorSourceErrors;

/// <summary>
/// Experimental coordinated mode: what a client's document source does ends the coordinator's engine or its own operation.
/// Every case must show its bug (exit 0, the known-bad engine) or none may (exit 10, the fix). A mix exits 2.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = context.SharedDatabaseRoot
            ?? Path.Combine(Path.GetTempPath(), "CoordinatorSourceErrors-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            // A development prerelease build refuses to open files until this is acknowledged.
            typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
                ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

            var results = new List<bool>();
            foreach (var (name, reproduce) in Cases())
            {
                var shown = reproduce(Path.Combine(directory, name + ".db"));
                Console.WriteLine(name + ": " + (shown ? "bug" : "fixed"));
                results.Add(shown);
            }
            if (results.Distinct().Count() != 1) throw new InvalidOperationException("Only some of the cases show their bug.");
            host.SendResult(results[0], results[0] ? "The bugs reproduced." : "The bugs did not reproduce.");
            Console.WriteLine(results[0] ? "REPRODUCED: every case shows its bug." : "FIXED: no case shows its bug.");
            return results[0] ? 0 : 10;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 2;
        }
    }

    private static IEnumerable<(string, Func<string, bool>)> Cases() => new (string, Func<string, bool>)[]
    {
        ("disconnect", Disconnects),
        ("file-storage", UsesFileStorage)
    };

    /// <summary>A client that goes away during an insert must not stop the engine of the coordinator.</summary>
    private static bool Disconnects(string path)
    {
        using var host = new CoordinatedEngine(path);
        var client = new CoordinatedEngine(path);
        host.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);

        IEnumerable<BsonDocument> source()
        {
            yield return new BsonDocument { ["_id"] = 2 };
            client.Dispose();
            yield return new BsonDocument { ["_id"] = 3 };
        }
        try
        {
            client.Insert("rows", source(), BsonAutoId.Int32);
            throw new InvalidOperationException("The interrupted insert reported success.");
        }
        catch (Exception error) when (!error.Message.StartsWith("The interrupted")) { }

        // Waits for the lock of the interrupted insert, which has to be rolled back first.
        try { host.Insert("rows", new[] { new BsonDocument { ["_id"] = 4 } }, BsonAutoId.Int32); }
        catch (Exception first)
        {
            if (!IsStopped(host)) throw;
            Console.WriteLine("Stopped: " + first.Message);
            return true;
        }
        using var db = new LiteDatabase(host, disposeOnClose: false);
        var ids = string.Join(",", db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32));
        if (ids != "1,4") throw new InvalidOperationException("Unexpected rows: " + ids);
        return false;
    }

    /// <summary>
    /// An operation that meets the engine while it stops can fail with another error, such as a disposed reader.
    /// So the next ones decide: a stopped engine refuses them as closed, and one that still works is not this bug.
    /// </summary>
    private static bool IsStopped(CoordinatedEngine host)
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(10); Thread.Sleep(20))
        {
            try
            {
                host.Insert("rows", new[] { new BsonDocument { ["_id"] = 5 } }, BsonAutoId.Int32);
                return false;
            }
            catch (Exception error) when (error.Message.Contains("Engine closed")) { return true; }
            catch (Exception) { }
        }
        return false;
    }

    /// <summary>FileStorage deletes a file inside a document source, which a client could not do.</summary>
    private static bool UsesFileStorage(string path)
    {
        using var host = new CoordinatedEngine(path);
        using var client = new CoordinatedEngine(path);
        using var db = new LiteDatabase(client, disposeOnClose: false);
        db.FileStorage.Upload("file", "a.bin", new MemoryStream(new byte[10]));
        try
        {
            if (!db.FileStorage.Delete("file")) throw new InvalidOperationException("The file was not found.");
        }
        catch (Exception error) when (error is NullReferenceException || error.Message.Contains("NullReferenceException"))
        {
            // The coordinator took the nested request for a document of the source.
            Console.WriteLine("Refused: " + error.Message);
            return true;
        }
        if (db.FileStorage.Exists("file")) throw new InvalidOperationException("The file is still there.");
        return false;
    }
}
