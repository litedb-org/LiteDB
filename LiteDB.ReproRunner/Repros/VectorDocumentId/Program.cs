using System;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace VectorDocumentId;

/// <summary>
/// A row with a vector as _id makes its collection unreadable. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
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
            ?? Path.Combine(Path.GetTempPath(), "VectorDocumentId-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "REPRODUCED: a collection with a vector as _id cannot be read" : "FIXED: rows with vector ids are found, updated and deleted");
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
    /// Stores a row with a vector as _id. Returns true when the collection cannot be used afterwards, false when rows with
    /// such ids are found, updated and deleted. Any other result throws and proves neither state.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        using var db = new LiteDatabase(databasePath);
        var rows = db.GetCollection("rows");
        rows.Insert(Row(1));

        try
        {
            rows.Insert(Row(2));
        }
        catch (NotImplementedException)
        {
            return true;
        }

        Require(rows.FindById(Id(1))?["n"] == 1, "FindById");
        Require(rows.Update(Row(1)), "Update");
        Require(rows.Delete(Id(2)), "Delete");
        Require(rows.FindAll().Count() == 1, "FindAll");
        return false;

        static BsonValue Id(int n) => new BsonVector(new[] { (float)n, 0.5f });
        static BsonDocument Row(int n) => new() { ["_id"] = Id(n), ["n"] = n };
        static void Require(bool condition, string step)
        {
            if (!condition) throw new InvalidOperationException($"{step} gave a wrong result.");
        }
    }
}
