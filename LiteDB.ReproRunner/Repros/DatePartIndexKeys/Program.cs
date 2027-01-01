using System;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace DatePartIndexKeys;

/// <summary>
/// Inserts a UTC date with an index on its local hour, in Vienna. The known-bad engine stores the UTC hour in the index, so
/// a query with it returns other rows than one without (exit 0). The fix returns the same rows (exit 10, required by
/// repro.json). Any other outcome exits 2.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        // A development prerelease build refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
        var context = ReproContext.FromEnvironment();
        var root = string.IsNullOrEmpty(context.SharedDatabaseRoot) ? Path.GetTempPath() : context.SharedDatabaseRoot;
        var directory = Path.Combine(root, "lr-part-" + Guid.NewGuid().ToString("N").Substring(0, 12));
        Directory.CreateDirectory(directory);

        try
        {
            UseLocalZone();
            var outcome = Reproduce(Path.Combine(directory, "r.db"));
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
        finally
        {
            try { Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static string Reproduce(string path)
    {
        using var db = new LiteDatabase(path);
        db.GetCollection("indexed").EnsureIndex("hour", "HOUR($.t)");
        var found = new[] { "plain", "indexed" }.Select(name =>
        {
            var rows = db.GetCollection(name);
            rows.Insert(new BsonDocument { ["_id"] = 1, ["t"] = new DateTime(2020, 7, 1, 10, 0, 0, DateTimeKind.Utc) });
            return $"{rows.Find("HOUR($.t) = 10").Count()} at 10:00 and {rows.Find("HOUR($.t) = 12").Count()} at 12:00";
        }).ToArray();

        if (found[0] != "0 at 10:00 and 1 at 12:00") return "UNEXPECTED: without an index " + found[0];
        if (found[1] == found[0]) return "FIXED: with and without an index " + found[0];
        if (found[1] == "1 at 10:00 and 0 at 12:00") return $"REPRODUCED: without an index {found[0]}, with one {found[1]}";
        return "UNEXPECTED: with an index " + found[1];
    }

    /// <summary>CI runs in UTC, which has no summer time. .NET has no API to replace the local zone of a process.</summary>
    private static void UseLocalZone()
    {
        const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        TimeZoneInfo.ClearCachedData();
        var cache = typeof(TimeZoneInfo).GetField("s_cachedData", any)!.GetValue(null)!;
        cache.GetType().GetField("_localTimeZone", any)!.SetValue(cache, TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna"));
        if (new DateTime(2020, 7, 1, 10, 0, 0, DateTimeKind.Utc).ToLocalTime().Hour != 12) throw new InvalidOperationException("The local zone was not replaced.");
    }
}
