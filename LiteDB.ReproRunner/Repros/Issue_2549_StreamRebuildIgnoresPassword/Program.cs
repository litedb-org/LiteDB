using System;
using System.IO;
using System.Text;
using LiteDB;
using LiteDB.Engine;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_2549_StreamRebuildIgnoresPassword;

/// <summary>
/// Since 5.0.18 a stream database is never rebuilt (#2549), so Rebuild cannot set a password there. The known-bad engine
/// answers 0 as after a successful rebuild and leaves the documents readable (exit 0). The fix refuses the
/// password with NotSupportedException, keeps the documents, and still answers 0 to a plain Rebuild (exit 10,
/// required by repro.json). Any other outcome exits 2.
/// </summary>
internal static class Program
{
    private const string Marker = "SECRETMARKER";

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
        using var stream = new MemoryStream();
        using var db = new LiteDatabase(stream);
        var rows = db.GetCollection("rows");
        rows.Insert(new BsonDocument { ["_id"] = 1, ["value"] = Marker });

        if (db.Rebuild() != 0) return "UNEXPECTED: a plain Rebuild of a stream did not answer 0";

        long? answer = null;
        try { answer = db.Rebuild(new RebuildOptions { Password = "new" }); }
        catch (NotSupportedException) { }

        db.Checkpoint();
        var readable = Encoding.UTF8.GetString(stream.ToArray()).Contains(Marker);
        var count = rows.Count();

        if (count != 1) return $"UNEXPECTED: {count} documents instead of 1";
        if (answer == 0 && readable) return "REPRODUCED: Rebuild with a password answered 0 and the documents are readable in the stream";
        if (answer == null && readable) return "FIXED: Rebuild refused the password and kept the documents";
        return $"UNEXPECTED: answer {answer}, readable {readable}";
    }
}
