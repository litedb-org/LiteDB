using System;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3273_ParameterWithoutValue;

/// <summary>
/// Repro of LiteDB issue #3273. Exit 0: the misspelled parameter deleted every row. Exit 10, required by repro.json:
/// it was refused and no row was deleted. Anything else exits 2.
/// </summary>
internal static class Program
{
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
            return reproduced ? 0 : outcome.StartsWith("FIXED", StringComparison.Ordinal) ? 10 : 2;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 2;
        }
    }

    /// <summary>
    /// "N &gt; @mni" with a value for "min" only. The known-bad engine reads @mni as null and deletes all three rows.
    /// </summary>
    private static string Reproduce()
    {
        // A development prerelease build refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
        using var db = new LiteDatabase(":memory:");
        var rows = db.GetCollection("rows");
        foreach (var n in new[] { 1, 5, 9 }) rows.Insert(new BsonDocument { ["_id"] = n, ["N"] = n });

        var values = new BsonDocument { ["min"] = 5 };
        if (rows.Count("N > @min", values) != 1) return "UNEXPECTED: the spelled parameter does not work";

        try
        {
            var deleted = rows.DeleteMany("N > @mni", values);
            return deleted == 3 && rows.Count() == 0 ? "REPRODUCED: 3 deleted" : $"UNEXPECTED: {deleted} deleted";
        }
        catch (LiteException error) when (error.Message.Contains("@mni"))
        {
            return rows.Count() == 3 ? "FIXED: " + error.Message : "UNEXPECTED: rows are missing after the error";
        }
    }
}
