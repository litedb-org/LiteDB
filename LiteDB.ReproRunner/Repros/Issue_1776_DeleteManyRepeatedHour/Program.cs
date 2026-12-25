using System;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_1776_DeleteManyRepeatedHour;

/// <summary>
/// Two documents have dates one hour apart as _id. In Moscow both are 01:30 on 2014-10-26, because the clock went back.
/// The known-bad engine deletes the first when asked to delete the second (exit 0). The fix deletes the second (exit 10,
/// required by repro.json). Any other outcome exits 2.
/// </summary>
internal static class Program
{
    private static readonly DateTime First = new DateTime(2014, 10, 25, 21, 30, 0, DateTimeKind.Utc);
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
        var directory = Path.Combine(root, "lr-del-" + Guid.NewGuid().ToString("N").Substring(0, 12));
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
        var rows = db.GetCollection("rows");
        rows.Insert(new BsonDocument { ["_id"] = First, ["name"] = "first" });
        rows.Insert(new BsonDocument { ["_id"] = Second, ["name"] = "second" });

        var deleted = rows.DeleteMany("$.name = 'second'");
        var left = string.Join(",", rows.FindAll().Select(x => x["name"].AsString));

        if (deleted == 1 && left == "first") return "FIXED: only the first document is left";
        if (deleted == 1 && left == "second") return "REPRODUCED: DeleteMany(name = 'second') deleted the first document";
        return $"UNEXPECTED: {deleted} deleted, left: {left}";
    }

    /// <summary>CI runs in UTC, which has no summer time. .NET has no API to replace the local zone of a process.</summary>
    private static void UseLocalZone()
    {
        const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        TimeZoneInfo.ClearCachedData();
        var cache = typeof(TimeZoneInfo).GetField("s_cachedData", any)!.GetValue(null)!;
        cache.GetType().GetField("_localTimeZone", any)!.SetValue(cache, TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow"));
        if (First.ToLocalTime().Hour != 1 || Second.ToLocalTime().Hour != 1) throw new InvalidOperationException("The local zone was not replaced.");
    }
}
