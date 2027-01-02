using System;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3192_SharedExpressionText;

/// <summary>
/// Counts the rows of two filters in both orders. A document without Tags is selected by the [*] form only. The
/// known-bad engine gives both filters the count of the first one (exit 0). The fix gives each its own count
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
        rows.Insert(new BsonDocument { ["_id"] = 1 });

        // Compiled expressions are kept per process and by text, so each order has a number of its own.
        var valueFirst = rows.Count("$.Tags ALL > 1");
        var itemsSecond = rows.Count("$.Tags[*] ALL > 1");
        var itemsFirst = rows.Count("$.Tags[*] ALL > 2");
        var valueSecond = rows.Count("$.Tags ALL > 2");
        var counts = $"Tags: {valueFirst} first, {valueSecond} second; Tags[*]: {itemsFirst} first, {itemsSecond} second";

        if (valueFirst != 0 || itemsFirst != 1) return "UNEXPECTED: " + counts;
        if (valueSecond == 0 && itemsSecond == 1) return "FIXED: " + counts;
        return valueSecond == 1 && itemsSecond == 0 ? "REPRODUCED: " + counts : "UNEXPECTED: " + counts;
    }
}
