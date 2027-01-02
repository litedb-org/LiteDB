using System;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace MaxDateOtherZone;

/// <summary>
/// Writes DateTime.MaxValue, a common "no end date", with an index in Vienna, and searches it in New York, as after moving
/// the file to another machine. The known-bad engine misses it through the index (exit 0). The fix finds it (exit 10,
/// required by repro.json). Any other outcome exits 2.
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
        var directory = Path.Combine(root, "lr-zone-" + Guid.NewGuid().ToString("N").Substring(0, 12));
        Directory.CreateDirectory(directory);

        try
        {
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
        UseLocalZone("Europe/Vienna", 12);
        using (var db = new LiteDatabase(path))
        {
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("end", "$.end");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["end"] = DateTime.MaxValue });
            if (rows.Find(Query.EQ("$.end", DateTime.MaxValue)).Count() != 1) return "UNEXPECTED: not found where it was written";
        }

        UseLocalZone("America/New_York", 6);
        using (var db = new LiteDatabase(path))
        {
            var rows = db.GetCollection("rows");
            var index = rows.Find(Query.EQ("$.end", DateTime.MaxValue)).Count();
            rows.DropIndex("end");
            var scan = rows.Find(Query.EQ("$.end", DateTime.MaxValue)).Count();

            if (scan == 1 && index == 1) return "FIXED: found in the other time zone with and without an index";
            if (scan == 1 && index == 0) return "REPRODUCED: found in the other time zone without an index, but not with one";
            return $"UNEXPECTED: found {scan} without an index and {index} with one";
        }
    }

    /// <summary>CI runs in UTC, which has no summer time. .NET has no API to replace the local zone of a process.</summary>
    private static void UseLocalZone(string zone, int hour)
    {
        const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        TimeZoneInfo.ClearCachedData();
        var cache = typeof(TimeZoneInfo).GetField("s_cachedData", any)!.GetValue(null)!;
        cache.GetType().GetField("_localTimeZone", any)!.SetValue(cache, TimeZoneInfo.FindSystemTimeZoneById(zone));
        if (new DateTime(2020, 7, 1, 10, 0, 0, DateTimeKind.Utc).ToLocalTime().Hour != hour) throw new InvalidOperationException("The local zone was not replaced.");
    }
}
