using System;
using System.IO;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3193_OversizedVector;

/// <summary>
/// Repro of LiteDB issue #3193. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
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
            ?? Path.Combine(Path.GetTempPath(), "Issue_3193_OversizedVector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "REPRODUCED: the refused vector stopped the engine" : "FIXED: the vector is refused and the database stays usable");
            return reproduced ? 0 : 10;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    /// <summary>
    /// Inserts a document with an oversized vector and then a valid one. Returns true when the valid one
    /// fails with error 999, false when only the oversized one is refused, as ordinary invalid input.
    /// Any other result throws and proves neither state.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        const int damagedFile = 999;
        using var db = new LiteDatabase(databasePath);
        var rows = db.GetCollection("rows");
        rows.Insert(new BsonDocument { ["_id"] = 1 });

        var vector = new BsonVector(new float[ushort.MaxValue + 1]);
        var refusal = Error(() => rows.Insert(new BsonDocument { ["_id"] = 2, ["list"] = new BsonArray { vector } }));
        var later = Error(() => rows.Insert(new BsonDocument { ["_id"] = 3 }));
        Console.WriteLine($"Oversized vector: {refusal?.Message ?? "accepted"}");
        Console.WriteLine($"Valid document after it: {later?.Message ?? "accepted"}");

        if (refusal?.ErrorCode == damagedFile && later?.ErrorCode == damagedFile) return true;
        if (refusal != null && refusal.ErrorCode != damagedFile && later == null && rows.Count() == 2) return false;

        throw new InvalidOperationException("Unexpected result.");

        static LiteException? Error(Action write)
        {
            try
            {
                write();
                return null;
            }
            catch (LiteException error)
            {
                return error;
            }
        }
    }
}
