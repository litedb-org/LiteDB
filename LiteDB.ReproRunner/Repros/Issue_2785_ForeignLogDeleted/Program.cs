using System;
using System.IO;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_2785_ForeignLogDeleted;

/// <summary>
/// Repro of LiteDB issue #2785. Exit code 0 means the bug reproduced, which the known-bad
/// LiteDB pinned in the .csproj must do; any other exit code means it did not, which the fixed
/// source must do. Catch the bug's own exception inside <see cref="Reproduce"/>: an escaping
/// exception counts as "did not reproduce".
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = context.SharedDatabaseRoot
            ?? Path.Combine(Path.GetTempPath(), "Issue_2785_ForeignLogDeleted-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        // The published prerelease asks for this before it opens a database.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "The bug reproduced." : "The bug did not reproduce.");
            return reproduced ? 0 : 1;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    /// <summary>Returns true only when the wrong behavior of issue #2785 is observed.</summary>
    private static bool Reproduce(string databasePath)
    {
        var log = Path.Combine(Path.GetDirectoryName(databasePath)!, "repro-log.db");
        var (older, newer, wal) = Generations(databasePath, log);

        // The older copy comes back, for example from a backup, while the newer log stays beside it.
        File.Delete(log);
        File.WriteAllBytes(databasePath, older);
        File.WriteAllBytes(log, wal);
        LiteException? refusal = null;
        try { using var db = new LiteDatabase(databasePath); _ = Value(db); }
        catch (LiteException error) { refusal = error; }
        var kept = File.Exists(log) && File.ReadAllBytes(log).AsSpan().SequenceEqual(wal);
        if (refusal == null && !kept) return true;
        if (refusal?.ErrorCode != LiteException.INVALID_DATABASE || !kept)
            throw new InvalidOperationException("Neither the deletion nor the expected refusal happened.", refusal);

        // The log still completes the data file that it belongs to.
        File.WriteAllBytes(databasePath, newer);
        using (var db = new LiteDatabase(databasePath))
            if (Value(db) != 3) throw new InvalidOperationException("The log lost its commit.");
        return false;
    }

    /// <summary>A data file with value 1, a later one with value 2, and the log of the later one with value 3.</summary>
    private static (byte[] Older, byte[] Newer, byte[] Wal) Generations(string path, string log)
    {
        using var db = new LiteDatabase(path);
        db.CheckpointSize = 0;
        Write(db, 1);
        db.Checkpoint();
        var older = Read(path);
        Write(db, 2);
        db.Checkpoint();
        Write(db, 3);
        return (older, Read(path), Read(log));
    }

    private static void Write(LiteDatabase db, int value) =>
        db.GetCollection("docs").Upsert(new BsonDocument { ["_id"] = 1, ["value"] = value });

    private static int Value(LiteDatabase db) => db.GetCollection("docs").FindById(1)["value"].AsInt32;

    private static byte[] Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}
