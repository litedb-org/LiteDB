using System;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_2981_DeepDocument;

/// <summary>
/// A document nested deeper than the reader accepts. The known-bad engine stores it, and reading it stops the
/// engine (exit 0). The fix refuses the insert and goes on (exit 10, required by repro.json). Any other outcome exits 2.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = context.SharedDatabaseRoot
            ?? Path.Combine(Path.GetTempPath(), "Issue_2981_DeepDocument-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "The bug reproduced." : "The bug did not reproduce.");
            Console.WriteLine(reproduced ? "REPRODUCED: a stored document stops the engine." : "FIXED: the document was refused.");
            return reproduced ? 0 : 10;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 2;
        }
    }

    /// <summary>
    /// Returns true only when the wrong behavior of issue #2981 is observed: the insert is accepted, and reading
    /// the document back stops the engine for the healthy document next to it. False when the insert is refused
    /// with an ordinary error and the engine goes on. Anything else throws, which fails the repro.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // A development prerelease build refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        BsonValue value = new BsonDocument { ["leaf"] = true };
        for (var i = 0; i < 300; i++) value = new BsonDocument { ["next"] = value };

        using var db = new LiteDatabase(databasePath);
        var rows = db.GetCollection("rows");
        rows.Insert(new BsonDocument { ["_id"] = 1 });

        try
        {
            rows.Insert(new BsonDocument { ["_id"] = 2, ["Value"] = value });
            db.Checkpoint();
        }
        catch (LiteException refused) when (refused.ErrorCode == LiteException.DOCUMENT_MAX_DEPTH)
        {
            if (rows.FindAll().Count() != 1) throw new InvalidOperationException("The refused insert changed the collection.");
            Console.WriteLine("Refused: " + refused.Message);
            return false;
        }

        try
        {
            rows.FindById(2);
        }
        catch (LiteException stopped)
        {
            Console.WriteLine("Stored, but unreadable: " + stopped.Message);
        }

        try
        {
            rows.FindById(1);
            throw new InvalidOperationException("The document was accepted and the healthy one is still readable.");
        }
        catch (LiteException stopped)
        {
            Console.WriteLine("The healthy document is unreadable too: " + stopped.Message);
            return true;
        }
    }
}
