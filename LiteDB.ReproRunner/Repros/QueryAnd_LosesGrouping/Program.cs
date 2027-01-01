using System;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace QueryAnd_LosesGrouping;

/// <summary>
/// Deletes the documents of Query.And("a = 1 OR a = 2", "b = 1"). The known-bad engine binds the AND to `a = 2`
/// only and also deletes the document a = 1, b = 2 (exit 0). The fix deletes just the two documents that match
/// (exit 10, required by repro.json). Anything else exits 2.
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

    private static string Reproduce()
    {
        // A development prerelease build refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
        using var db = new LiteDatabase(":memory:");
        var rows = db.GetCollection("c");
        for (var a = 1; a <= 3; a++)
        for (var b = 1; b <= 2; b++)
            rows.Insert(new BsonDocument { ["_id"] = $"a{a}b{b}", ["a"] = a, ["b"] = b });

        var deleted = rows.DeleteMany(Query.And("a = 1 OR a = 2", "b = 1"));
        var left = string.Join(",", rows.FindAll().Select(x => x["_id"].AsString).OrderBy(x => x, StringComparer.Ordinal));
        var result = $"{deleted} deleted, left {left}";

        if (deleted == 2 && left == "a1b2,a2b2,a3b1,a3b2") return "FIXED: " + result;
        return deleted == 3 && left == "a2b2,a3b1,a3b2" ? "REPRODUCED: " + result : "UNEXPECTED: " + result;
    }
}
