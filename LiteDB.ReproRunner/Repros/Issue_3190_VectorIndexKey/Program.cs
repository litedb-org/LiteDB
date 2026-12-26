using System;
using System.IO;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3190_VectorIndexKey;

/// <summary>
/// Repro of LiteDB issue #3190 (guard: Issue3190_Tests). The index page reader took the key type from
/// 6 bits, so a BsonVector key (type 100) was read back as type 36 and every operation that walked
/// the index threw NotImplementedException.
///
/// Exit code 0: the defect reproduced (the known-bad LiteDB must do this). Exit code 1: the fixed
/// behavior was verified in full (the candidate must do this). Exit code 2: anything else.
/// </summary>
internal static class Program
{
    private const int Reproduced = 0;
    private const int Fixed = 1;
    private const int Inconclusive = 2;

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = Path.Combine(context.SharedDatabaseRoot ?? Path.GetTempPath(), "Issue_3190_VectorIndexKey-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        // A development prerelease build (LITEDB_PREDEV) refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        try
        {
            var (code, summary) = Run(Path.Combine(directory, "repro.db"));
            host.SendResult(code == Reproduced, summary);
            return code;
        }
        catch (Exception error)
        {
            host.SendResult(false, $"INCONCLUSIVE: {error.GetType().Name}: {error.Message}", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return Inconclusive;
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }

    private static (int Code, string Summary) Run(string path)
    {
        using (var db = new LiteDatabase(path))
        {
            var docs = db.GetCollection("docs");
            docs.EnsureIndex("ix", "$.Vec");
            docs.Insert(Row(1));
            try
            {
                docs.Insert(Row(2));
            }
            catch (NotImplementedException)
            {
                return (Reproduced, "REPRODUCED: the second insert cannot read the vector index key of the first");
            }
        }

        using (var db = new LiteDatabase(path))
        {
            var docs = db.GetCollection("docs");
            Require(docs.FindOne("$.Vec = @0", new BsonVector(new[] { 2f, 2f }))?["_id"].AsInt32 == 2, "the index does not find _id 2");
            Require(docs.Update(Row(1)), "the update of _id 1 found no document");
            Require(docs.Delete(2), "the delete of _id 2 found no document");
            Require(docs.DropIndex("ix"), "DropIndex found no index");
            Require(docs.Count() == 1, $"the collection holds {docs.Count()} documents, expected 1");
        }

        return (Fixed, "FIXED: the collection with a vector in an ordinary index accepts insert, query, update, delete and DropIndex");
    }

    private static BsonDocument Row(int id) => new() { ["_id"] = id, ["Vec"] = new BsonVector(new[] { (float)id, id }) };

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
