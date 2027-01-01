using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace CallerErrorStopsEngine;

/// <summary>
/// An error that belongs to the caller, not to the storage, stops the engine for everyone.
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
            ?? Path.Combine(Path.GetTempPath(), "CallerErrorStopsEngine-" + Guid.NewGuid().ToString("N"));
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
        ("source", path => Stops(path, db => db.GetCollection("rows").Insert(Failing()), typeof(FileNotFoundException))),
        ("external-file", path => Stops(path, db => db.Execute("SELECT $ FROM $file('" + path.Replace('\\', '/').Replace("'", "\\'") + ".missing.json')").ToList(),
            typeof(FileNotFoundException))),
        ("pragma", path => Stops(path, db => db.Pragma("USER_VERSION", "abc"), typeof(FormatException))),
        ("dump", path => Stops(path, db =>
        {
            db.BeginTrans();
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2, ["data"] = new byte[200_000] });
            db.Execute("SELECT $ FROM $dump").ToList();
            if (!db.Rollback()) throw new InvalidOperationException("The transaction was lost.");
        }, null))
    };

    private static IEnumerable<BsonDocument> Failing()
    {
        yield return new BsonDocument { ["_id"] = 2 };
        throw new FileNotFoundException("The caller's own file is missing.");
    }

    /// <summary>
    /// Runs the caller's mistake and returns whether the engine is stopped afterwards. An engine that goes on
    /// must have reported <paramref name="expected"/> and kept exactly the committed row.
    /// </summary>
    private static bool Stops(string path, Action<LiteDatabase> mistake, Type? expected)
    {
        using var db = new LiteDatabase(path);
        db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
        db.Checkpoint();
        Exception? reported = null;
        try { mistake(db); }
        catch (Exception error) { reported = error; }

        int count;
        try { count = db.GetCollection("rows").FindAll().Count(); }
        catch (Exception stopped) when (stopped.Message.Contains("Engine closed"))
        {
            Console.WriteLine("Stopped: " + stopped.Message);
            return true;
        }
        if (count != 1) throw new InvalidOperationException("The failed operation changed the collection.");
        if (reported?.GetType() != expected) throw new InvalidOperationException("Unexpected error: " + reported);
        return false;
    }
}
