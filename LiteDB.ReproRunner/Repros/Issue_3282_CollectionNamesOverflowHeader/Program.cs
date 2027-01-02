using System;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3282_CollectionNamesOverflowHeader;

/// <summary>
/// Names of new collections that do not fit in the header page are noticed only at Commit, which stops the engine. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
/// in the .csproj must do. Exit code 10 means the fixed result was verified, which the fixed source must
/// do; repro.json requires it. An escaping exception exits with 1 and proves neither state.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = context.SharedDatabaseRoot
            ?? Path.Combine(Path.GetTempPath(), "Issue_3282_CollectionNamesOverflowHeader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "REPRODUCED: Commit overflows the header page and the engine stops" : "FIXED: the collection that does not fit is refused and the engine goes on");
            return reproduced ? 0 : 10;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            if (context.SharedDatabaseRoot == null)
            {
                try { Directory.Delete(directory, true); } catch (IOException) { }
            }
        }
    }

    /// <summary>
    /// Creates more collections in one transaction than the header page can name. Returns true when Commit fails and the
    /// engine is stopped, false when a collection is refused before and the engine goes on. Any other result throws.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        var row = new BsonDocument { ["_id"] = 1 };
        var stopped = false;
        using (var db = new LiteDatabase(databasePath))
        {
            db.GetCollection("first").Insert(row);

            db.BeginTrans();
            try
            {
                for (var i = 0; i < 400; i++) db.GetCollection("collection_with_a_long_name_" + i).Insert(row);
            }
            catch (LiteException error) when (error.ErrorCode == LiteException.INVALID_COLLECTION_NAME)
            {
                db.Rollback();
                db.GetCollection("second").Insert(row);
                if (db.GetCollectionNames().Count() != 2) throw new InvalidOperationException("Other collections than the two expected.");
                return false;
            }

            // Which error this is, and with which one the stopped engine answers, depends on where the last name that fits ends.
            if (!Fails(() => db.Commit())) throw new InvalidOperationException("The names fit in the header page.");
            stopped = Fails(() => db.GetCollection("second").Insert(row)) && Fails(() => db.GetCollection("first").Count());
        }

        // The file is undamaged: only the engine had stopped.
        using var reopened = new LiteDatabase(databasePath);
        reopened.GetCollection("second").Insert(row);
        if (!stopped || reopened.GetCollection("first").Count() != 1)
            throw new InvalidOperationException("The failed commit did something else than stop the engine.");
        return true;

        static bool Fails(Action action)
        {
            try
            {
                action();
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
