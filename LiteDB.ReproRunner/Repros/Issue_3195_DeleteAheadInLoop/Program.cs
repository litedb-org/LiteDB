using System;
using System.IO;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3195_DeleteAheadInLoop;

/// <summary>
/// Repro of LiteDB issue #3195. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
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
            ?? Path.Combine(Path.GetTempPath(), "Issue_3195_DeleteAheadInLoop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(directory);
            host.SendResult(reproduced, reproduced ? "REPRODUCED: one loop stopped the engine and the other skipped rows" : "FIXED: both loops returned every row that still exists");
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
    /// Runs both programs of the issue. Returns true when the first stops with error 999 and the second skips rows,
    /// false when both return every row that still exists. Any other result throws and proves neither state.
    /// </summary>
    private static bool Reproduce(string directory)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        int? stopped = null;
        var kept = 0;
        try { kept = RemoveDuplicates(Path.Combine(directory, "duplicates.db")); }
        catch (LiteException error) { stopped = error.ErrorCode; Console.WriteLine($"Removing duplicates failed: {error.Message}"); }

        var returned = ReplaceNextRow(Path.Combine(directory, "replace.db"));
        Console.WriteLine($"Kept {kept} of 50 rows; the second loop returned {returned}");

        if (stopped == null && kept == 50 && returned == "1 2 3 5 6 7 8 9 10") return false;
        if (stopped == 999 && returned == "1 2 3 100") return true;

        throw new InvalidOperationException("Unexpected result.");
    }

    private static int RemoveDuplicates(string filename)
    {
        using var db = new LiteDatabase(filename);
        var col = db.GetCollection("users");

        db.BeginTrans();
        for (var i = 1; i <= 100; i++) // every email twice
            col.Insert(new BsonDocument { ["_id"] = i, ["email"] = "user" + (i + 1) / 2 });

        foreach (var user in col.FindAll())
            col.DeleteMany(Query.And(Query.EQ("email", user["email"]), Query.GT("_id", user["_id"])));

        db.Commit();
        return col.Count();
    }

    private static string ReplaceNextRow(string filename)
    {
        using var db = new LiteDatabase(filename);
        var col = db.GetCollection("users");
        var returned = new List<int>();

        db.BeginTrans();
        for (var i = 1; i <= 10; i++) col.Insert(new BsonDocument { ["_id"] = i });

        foreach (var user in col.FindAll())
        {
            returned.Add(user["_id"].AsInt32);
            if (user["_id"] == 3)
            {
                col.Delete(4);
                col.Insert(new BsonDocument { ["_id"] = 100 });
            }
        }

        db.Commit();
        return string.Join(" ", returned);
    }
}
