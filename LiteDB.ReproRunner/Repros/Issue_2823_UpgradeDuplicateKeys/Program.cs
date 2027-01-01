using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_2823_UpgradeDuplicateKeys;

/// <summary>
/// Repro of LiteDB issue #2823. Exit code 0 means the bug reproduced, which the known-bad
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
        // A development prerelease build (LITEDB_PREDEV) refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
        var directory = context.SharedDatabaseRoot
            ?? Path.Combine(Path.GetTempPath(), "Issue_2823_UpgradeDuplicateKeys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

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

    /// <summary>
    /// Returns true only when both v4 files are refused with the duplicate key error. Returns false only when both upgrade and
    /// every document of the source is either imported or in _rebuild_errors. Everything else throws.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // ItemInfo: 31 documents, 5 _id values stored twice. rows: 5 documents, 2 _id values in two spellings.
        var reported = Upgrade(databasePath, "issue2405.db", "ItemInfo", 26, 5);
        var collisions = Upgrade(databasePath, "collisions.db", "rows", 3, 2);

        if (reported != collisions) throw new InvalidOperationException("Only one of the two files was refused.");

        return reported;
    }

    private static bool Upgrade(string databasePath, string entry, string collection, int kept, int rejected)
    {
        var path = Path.ChangeExtension(databasePath, entry);

        // written by LiteDB 4.1.4, see LiteDB.Tests/Resources/RegressionFixtures.md
        using (var zip = ZipFile.OpenRead(LiteDB.Tests.ArtifactFixtures.Path("DuplicateKeys_4_1_4.zip")))
        {
            zip.GetEntry(entry).ExtractToFile(path);
        }

        try
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = path, Upgrade = true });
            var documents = db.GetCollection(collection).Count();
            var errors = db.GetCollection("_rebuild_errors").FindAll().Count(x => x["collection"] == collection);

            if (documents != kept || errors != rejected)
                throw new InvalidOperationException($"{entry}: {documents} documents and {errors} reports, expected {kept} and {rejected}.");

            return false;
        }
        catch (LiteException error) when (error.ErrorCode == LiteException.INDEX_DUPLICATE_KEY)
        {
            return true;
        }
    }
}
