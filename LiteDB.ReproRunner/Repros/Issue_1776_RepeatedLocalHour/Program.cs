using System;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_1776_RepeatedLocalHour;

/// <summary>
/// Stores two dates one hour apart, in the hour that ends summer time in Vienna, and rebuilds the file. The known-bad
/// engine stores the first one an hour later (exit 0). The fix keeps both (exit 10, required by repro.json). Any other
/// outcome exits 2.
/// </summary>
internal static class Program
{
    private static readonly DateTime First = new DateTime(2020, 10, 25, 0, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Second = First.AddHours(1);

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        // A development prerelease build refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
        var context = ReproContext.FromEnvironment();
        var root = string.IsNullOrEmpty(context.SharedDatabaseRoot) ? Path.GetTempPath() : context.SharedDatabaseRoot;
        var directory = Path.Combine(root, "lr1776-" + Guid.NewGuid().ToString("N").Substring(0, 12));
        Directory.CreateDirectory(directory);

        try
        {
            UseViennaAsLocalZone();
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
        using (var db = new LiteDatabase(path))
        {
            db.GetCollection("rows").Insert(new[] { First, Second }.Select((x, i) => new BsonDocument { ["_id"] = i, ["date"] = x }));
        }

        var before = Read(path);
        if (!before.SequenceEqual(new[] { First, Second })) return "UNEXPECTED: wrong before the rebuild: " + Show(before);

        using (var db = new LiteDatabase(path)) db.Rebuild();

        var after = Read(path);
        if (after.SequenceEqual(before)) return "FIXED: rebuilt with " + Show(after);
        if (after.SequenceEqual(new[] { Second, Second })) return $"REPRODUCED: {Show(before)} became {Show(after)}";
        return "UNEXPECTED: rebuilt with " + Show(after);
    }

    private static DateTime[] Read(string path)
    {
        using var db = new LiteDatabase(path);
        db.UtcDate = true;
        var dates = db.GetCollection("rows").FindAll().OrderBy(x => x["_id"].AsInt32).Select(x => x["date"].AsDateTime).ToArray();
        db.UtcDate = false;
        return dates;
    }

    private static string Show(DateTime[] dates) => string.Join(" and ", dates.Select(x => x.ToString("HH:mm'Z'")));

    /// <summary>CI runs in UTC, which has no summer time. .NET has no API to replace the local zone of a process.</summary>
    private static void UseViennaAsLocalZone()
    {
        const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        TimeZoneInfo.ClearCachedData();
        var cache = typeof(TimeZoneInfo).GetField("s_cachedData", any)!.GetValue(null)!;
        cache.GetType().GetField("_localTimeZone", any)!.SetValue(cache, TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna"));
        if (First.ToLocalTime().Hour != 2 || Second.ToLocalTime().Hour != 2) throw new InvalidOperationException("The local zone was not replaced.");
    }
}
