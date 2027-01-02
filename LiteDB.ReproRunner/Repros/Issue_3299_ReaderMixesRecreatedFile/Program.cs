using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3299_ReaderMixesRecreatedFile;

/// <summary>
/// A reader mixes a file with the one that is stored again in the same tick of the clock after its deletion. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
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
            ?? Path.Combine(Path.GetTempPath(), "Issue_3299_ReaderMixesRecreatedFile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "REPRODUCED: a reader mixed two versions" : "FIXED: every reader was refused");
            return reproduced ? 0 : 10;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            if (context.SharedDatabaseRoot == null)
            {
                try { Directory.Delete(directory, true); } catch (IOException) { }
            }
        }
    }

    /// <summary>
    /// Deletes a file and stores it again with the same name and length while a reader is open. Returns true when a reader
    /// gets content of both, false when every reader is refused. Any other result throws.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        using var db = new LiteDatabase(databasePath);
        // Both versions get the same date only within one millisecond, so it takes some rounds (more on a slow machine).
        var rounds = 0;
        for (var time = Stopwatch.StartNew(); rounds < 1000 || time.Elapsed < TimeSpan.FromSeconds(10); rounds++)
        {
            db.BeginTrans(); // without commits in between, a round is fast enough
            Store(db, 1);
            using var reader = db.FileStorage.OpenRead("file");
            db.FileStorage.Delete("file");
            Store(db, 2);

            var content = new MemoryStream();
            var refused = false;
            try { reader.CopyTo(content); }
            catch (LiteException error) when (error.ErrorCode == LiteException.INVALID_FORMAT) { refused = true; }
            db.Rollback();
            if (refused) continue;

            var bytes = content.ToArray();
            if (bytes.Length == 2 && bytes[0] == 1 && bytes[1] == 2)
            {
                Console.WriteLine("Mixed in round " + rounds);
                return true;
            }
            throw new InvalidOperationException("The reader was not refused, but its content is not mixed either.");
        }
        return false;
    }

    /// <summary>Two chunks of one byte: the reader loads the first when it is opened, and the second later.</summary>
    private static void Store(LiteDatabase db, byte value)
    {
        using var writer = db.FileStorage.OpenWrite("file", "a.bin");
        for (var i = 0; i < 2; i++)
        {
            writer.WriteByte(value);
            writer.Flush();
        }
    }
}
