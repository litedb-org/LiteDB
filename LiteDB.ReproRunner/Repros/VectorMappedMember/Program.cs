using System;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace VectorMappedMember;

/// <summary>
/// A mapped class with a BsonVector member can be stored but not read. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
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
            ?? Path.Combine(Path.GetTempPath(), "VectorMappedMember-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "REPRODUCED: a stored BsonVector member cannot be read" : "FIXED: a stored BsonVector member is read back");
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
    /// Stores an object with a BsonVector member. Returns true when reading it fails with a mapping error (221), false when it
    /// comes back with its values. Any other result throws and proves neither state.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        const int mappingError = 221;
        using var db = new LiteDatabase(databasePath);
        var rows = db.GetCollection<Row>("rows");
        rows.Insert(new Row { Id = 1, Vector = new BsonVector(new[] { 1f, 2f }) });

        try
        {
            if (!rows.FindById(1).Vector!.Values.SequenceEqual(new[] { 1f, 2f })) throw new InvalidOperationException("The values differ.");
            return false;
        }
        catch (LiteException error) when (error.ErrorCode == mappingError)
        {
            Console.WriteLine(error.Message);
            return true;
        }
    }

    public class Row
    {
        public int Id { get; set; }
        public BsonVector? Vector { get; set; }
    }
}
