using System;
using System.IO;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3191_FirstLastIndexEmptyList;

/// <summary>
/// Repro of LiteDB issue #3191. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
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
            ?? Path.Combine(Path.GetTempPath(), "Issue_3191_FirstLastIndexEmptyList-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "REPRODUCED: documents without a value were rejected" : "FIXED: documents without a value were indexed as null");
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
    /// Inserts documents with an empty and a missing list, and a value that is not a string, into collections
    /// indexed by FIRST, LAST and MATCH. Returns true when every one is rejected with the reported
    /// NullReferenceException, false when every one is found through the index after reopening. Any other
    /// result throws and proves neither state.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        var expressions = new[] { "FIRST($.Tags[*])", "LAST($.Tags[*])", "MATCH($.Name, '^x([0-9])', 1)" };
        var rejected = 0;

        using (var db = new LiteDatabase(databasePath))
        {
            for (var i = 0; i < expressions.Length; i++)
            {
                var docs = db.GetCollection("docs" + i);
                docs.EnsureIndex("ix", expressions[i]);
                docs.Insert(new BsonDocument { ["_id"] = 1, ["Tags"] = new BsonArray { 7 }, ["Name"] = "x7" });

                foreach (var document in new[]
                {
                    new BsonDocument { ["_id"] = 2, ["Tags"] = new BsonArray(), ["Name"] = 5 },
                    new BsonDocument { ["_id"] = 3 }
                })
                {
                    try
                    {
                        docs.Insert(document);
                    }
                    catch (NullReferenceException)
                    {
                        rejected++;
                    }
                }
            }
        }

        using var reopened = new LiteDatabase(databasePath);
        for (var i = 0; i < expressions.Length; i++)
        {
            var query = reopened.GetCollection("docs" + i).Query().Where($"{expressions[i]} = null");
            if (query.GetPlan()["index"]["name"].AsString != "ix") throw new InvalidOperationException("The index was not used.");
            var found = query.ToList().Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();
            Console.WriteLine($"{expressions[i]} = null finds [{string.Join(", ", found)}]; {rejected} inserts were rejected");
            if (!found.SequenceEqual(rejected == 0 ? new[] { 2, 3 } : Array.Empty<int>()))
                throw new InvalidOperationException("Unexpected documents.");
        }

        if (rejected != 0 && rejected != 2 * expressions.Length)
            throw new InvalidOperationException($"Only {rejected} inserts were rejected.");
        return rejected != 0;
    }
}
