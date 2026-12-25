using System;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;
using LiteDB.Vector;

namespace RebuildExternalVector;

/// <summary>
/// Rebuild tries to read a vector stored outside its index node as a document. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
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
            ?? Path.Combine(Path.GetTempPath(), "RebuildExternalVector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "REPRODUCED: Rebuild read vectors as documents" : "FIXED: Rebuild reads only documents");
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
    /// Five rows with vectors of 2,000 values are rebuilt. Returns true when Rebuild reports errors for the intact file,
    /// false when it reports none and every row is there. Any other result throws and proves neither state.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        using var db = new LiteDatabase(databasePath);
        var rows = db.GetCollection("rows");
        rows.EnsureIndex("v", "$.v", new VectorIndexOptions(2_000));
        for (var id = 1; id <= 5; id++) rows.Insert(new BsonDocument { ["_id"] = id, ["v"] = new BsonVector(Vector(id)) });

        db.Rebuild();

        var ids = db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x);
        if (!ids.SequenceEqual(Enumerable.Range(1, 5))) throw new InvalidOperationException("The rows differ after the rebuild.");

        return db.GetCollection("_rebuild_errors").Count() switch
        {
            0 => false,
            5 => true,
            var count => throw new InvalidOperationException($"{count} rebuild errors; expected none or one for each vector.")
        };

        static float[] Vector(int id) => Enumerable.Range(0, 2_000).Select(i => (float)Math.Sin(id * 100 + i)).ToArray();
    }
}
