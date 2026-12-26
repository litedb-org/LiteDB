using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_2826_LegacyBrokenLinks;

/// <summary>
/// Repro of LiteDB issue #2826. Exit code 0 means the bug reproduced, which the known-bad
/// LiteDB pinned in the .csproj must do; exit code 1 means that the upgrade kept the other
/// 1023 documents and reported the lost one, which the fixed source must do. Exit code 2: anything else.
/// </summary>
internal static class Program
{
    private const int PageSize = 4096;

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = context.SharedDatabaseRoot
            ?? Path.Combine(Path.GetTempPath(), "Issue_2826_LegacyBrokenLinks-" + Guid.NewGuid().ToString("N"));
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
            return 2;
        }
    }

    /// <summary>Returns true only when the wrong behavior of issue #2826 is observed.</summary>
    private static bool Reproduce(string databasePath)
    {
        // 1024 documents written by LiteDB 4.1.4. The first extend page (type 5) belongs to one of them.
        var file = Fixture();
        var page = 0;
        while (file[page * PageSize + 4] != 5) page++;

        // link it to a page past the end of the file
        BitConverter.GetBytes(1_000_000u).CopyTo(file, page * PageSize + 9);
        File.WriteAllBytes(databasePath, file);

        // A development prerelease build (LITEDB_PREDEV) refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        try
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = databasePath, Upgrade = true });
            var documents = new[] { "integers", "guids", "objectids", "strings" }.Sum(x => db.GetCollection(x).FindAll().Count());
            var errors = db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).ToList();

            // the next page still names the one before it, so no document is lost, and the report names the repaired link
            if (documents != 1024 || errors.Count != 1 || !errors[0].Contains("(_id ") || !errors[0].Contains(" has a wrong link to page 1000000 "))
            {
                throw new InvalidOperationException($"The upgrade kept {documents} of 1024 documents and reported: {string.Join(" | ", errors)}");
            }

            return false;
        }
        catch (NullReferenceException)
        {
            // one broken link made the whole file impossible to upgrade
            return true;
        }
    }

    private static byte[] Fixture()
    {
        using var zip = ZipFile.OpenRead(LiteDB.Tests.ArtifactFixtures.Path("litedb-4.1.4-plain.zip"));
        using var source = zip.Entries.Single().Open();
        using var bytes = new MemoryStream();
        source.CopyTo(bytes);
        return bytes.ToArray();
    }
}
