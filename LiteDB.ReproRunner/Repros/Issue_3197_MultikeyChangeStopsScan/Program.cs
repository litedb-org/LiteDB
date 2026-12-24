using System;
using System.IO;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3197_MultikeyChangeStopsScan;

/// <summary>
/// Repro of LiteDB issue #3197. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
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
            ?? Path.Combine(Path.GetTempPath(), "Issue_3197_MultikeyChangeStopsScan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "REPRODUCED: the update skipped documents and the delete stopped" : "FIXED: both changes reached every document");
            return reproduced ? 0 : 10;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    /// <summary>
    /// Updates and deletes 20 documents that an index on their array items finds. Returns true when the
    /// update skips documents and the delete stops, false when both change every document. Any other
    /// result throws and proves neither state.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        const int count = 20;
        using var db = new LiteDatabase(databasePath);

        var updated = Fill(db, "updated").UpdateMany("{ tags: ARRAY(MAP($.tags[*] => @ + 100)) }", "$.tags[*] ANY >= 0");
        Console.WriteLine($"UpdateMany changed {updated} of {count} documents");

        int? deleted = null;
        try
        {
            deleted = Fill(db, "deleted").DeleteMany("$.tags[*] ANY >= 0");
            Console.WriteLine($"DeleteMany deleted {deleted} of {count} documents");
        }
        catch (LiteException error)
        {
            Console.WriteLine($"DeleteMany failed: {error.Message}");
        }

        if (updated == count && deleted == count && db.GetCollection("deleted").Count() == 0) return false;
        if (updated < count && deleted == null) return true;

        throw new InvalidOperationException("Unexpected result.");

        static ILiteCollection<BsonDocument> Fill(LiteDatabase db, string name)
        {
            var rows = db.GetCollection(name);
            rows.EnsureIndex("tags", "$.tags[*]");
            rows.Insert(Enumerable.Range(1, count).Select(i => new BsonDocument { ["_id"] = i, ["tags"] = new BsonArray(2 * i, 2 * i + 1) }));
            return rows;
        }
    }
}
