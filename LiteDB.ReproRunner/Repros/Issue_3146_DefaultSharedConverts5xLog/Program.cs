using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3146_DefaultSharedConverts5xLog;

/// <summary>
/// Phase-3 defect B (draft PR #3146), public API only. A LiteDB 5.0.21 data file and the
/// non-empty log a crashed 5.x application leaves (the repository's genuine fixture
/// LiteDB.Tests/Resources/LegacyWal_5_0_21.zip: row 7 checkpointed, row 8 only in the log),
/// opened through a default Shared connection string as the only process.
/// Exit 0 + REFUSAL_VERIFIED: the known-bad LOCK_TIMEOUT "Cannot convert" refusal, files unchanged.
/// Exit 2 + FIXED_VERIFIED: both rows, as Direct returns them. Exit 1: anything else.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = Path.Combine(context.SharedDatabaseRoot ?? Path.GetTempPath(),
            "Issue_3146_DefaultSharedConverts5xLog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
                ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
            var refused = Reproduce(directory);
            if (refused)
            {
                Console.WriteLine("REFUSAL_VERIFIED: the default Shared open refused the 5.0.21 pair with LOCK_TIMEOUT");
                host.SendResult(true, "The default writable Shared open refused a 5.x database with a leftover log.");
                return 0;
            }
            Console.WriteLine("FIXED_VERIFIED: the default Shared open converted the 5.0.21 pair with both rows");
            host.SendResult(false, "The default writable Shared open converted the pair.");
            return 2;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static bool Reproduce(string directory)
    {
        var path = Path.Combine(directory, "legacy.db");
        var log = Path.Combine(directory, "legacy-log.db");
        using (var zip = ZipFile.OpenRead(Fixture()))
        {
            zip.GetEntry("plain.db")!.ExtractToFile(path);
            zip.GetEntry("plain-log.db")!.ExtractToFile(log);
        }
        var data = File.ReadAllBytes(path);
        var wal = File.ReadAllBytes(log);
        if (wal.Length == 0) throw new InvalidOperationException("The fixture log must be non-empty");
        try
        {
            // No SharedOneFile choice: the selection an application gets by default.
            using var db = new LiteDatabase(new ConnectionString { Filename = path, Connection = ConnectionType.Shared });
            var values = db.GetCollection("rows").FindAll().OrderBy(x => x["_id"].AsInt32).Select(x => x["value"].AsInt32).ToArray();
            if (!values.SequenceEqual(new[] { 7, 8 })) throw new InvalidOperationException("Wrong rows: " + string.Join(",", values));
            return false;
        }
        catch (LiteException ex) when (ex.ErrorCode == LiteException.LOCK_TIMEOUT && ex.Message.Contains("Cannot convert this legacy database"))
        {
            if (!File.ReadAllBytes(path).SequenceEqual(data) || !File.ReadAllBytes(log).SequenceEqual(wal))
                throw new InvalidOperationException("The refusal changed a database file", ex);
            Console.WriteLine("refused: " + ex.Message);
            return true;
        }
    }

    // The checked-in genuine 5.0.21 fixture; no copy is added to the repro.
    private static string Fixture()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "LiteDB.Tests", "Resources", "LegacyWal_5_0_21.zip");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("LiteDB.Tests/Resources/LegacyWal_5_0_21.zip was not found above " + AppContext.BaseDirectory);
    }
}
