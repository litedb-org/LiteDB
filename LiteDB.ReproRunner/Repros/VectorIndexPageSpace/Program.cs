using System;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;
using LiteDB.Vector;

namespace VectorIndexPageSpace;

/// <summary>
/// Inserts into a vector index fail once a page is nearly full. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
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
            ?? Path.Combine(Path.GetTempPath(), "VectorIndexPageSpace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "REPRODUCED: an insert into a vector index stopped the engine" : "FIXED: the vector index takes every document");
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
    /// Inserts documents into a vector index of 768 dimensions. Returns true when one of them fails with error 999,
    /// false when all are stored and found. Any other result throws and proves neither state.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        const int count = 10;
        const int damagedFile = 999;
        using var db = new LiteDatabase(databasePath);
        var rows = db.GetCollection("rows");
        rows.EnsureIndex("v", "$.v", new VectorIndexOptions(768));

        for (var id = 1; id <= count; id++)
        {
            try
            {
                rows.Insert(new BsonDocument { ["_id"] = id, ["v"] = new BsonVector(Vector(id)) });
            }
            catch (LiteException error) when (error.ErrorCode == damagedFile)
            {
                Console.WriteLine($"Document {id}: {error.Message}");
                return true;
            }
        }

        for (var id = 1; id <= count; id++)
        {
            var nearest = rows.Query().TopKNear("$.v", Vector(id), 1).ToList();
            if (nearest.Count != 1 || nearest[0]["_id"].AsInt32 != id) throw new InvalidOperationException($"Document {id} was not found.");
        }
        return false;

        static float[] Vector(int id) => Enumerable.Range(0, 768).Select(i => (float)(i % (id + 1))).ToArray();
    }
}
