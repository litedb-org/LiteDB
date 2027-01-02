using System;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3198_RebuiltFilterText;

/// <summary>
/// Counts with one filter, then deletes with another that the optimizer rebuilds. On the known-bad engine both
/// have the same text, so the delete takes the rows of the first filter (exit 0). The fix deletes its own rows
/// (exit 10, required by repro.json). Anything else exits 2.
/// </summary>
internal static class Program
{
    private const string Flat = "(LENGTH(x) = 1 AND LENGTH(y) = 1 OR LENGTH(z) = 1)";
    private const string Rebuilt = "(LENGTH(x) = 1 AND (LENGTH(y) = 1 OR LENGTH(z) = 1 OR false)) OR LENGTH(x) = 9";

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        // A development prerelease build refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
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
        using var db = new LiteDatabase(":memory:");
        var rows = db.GetCollection("rows");
        // Every combination of x, y and z being empty or not.
        rows.InsertBulk(Enumerable.Range(0, 8).Select(i => new BsonDocument
        {
            ["_id"] = i,
            ["x"] = (i & 4) != 0 ? "a" : "",
            ["y"] = (i & 2) != 0 ? "a" : "",
            ["z"] = (i & 1) != 0 ? "a" : ""
        }));

        // (x and y) or z: 1, 3, 5, 6, 7. x and (y or z): 5, 6, 7.
        var counted = rows.Count(Flat);
        var deleted = rows.DeleteMany(Rebuilt);
        var left = string.Join(",", rows.FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x));
        var seen = $"the first filter counted {counted}, the second deleted {deleted}, left are {left}";

        if (counted == 5 && deleted == 5 && left == "0,2,4") return "REPRODUCED: rows 1 and 3 do not match but are gone: " + seen;
        if (counted == 5 && deleted == 3 && left == "0,1,2,3,4") return "FIXED: " + seen;
        return "UNEXPECTED: " + seen;
    }
}
