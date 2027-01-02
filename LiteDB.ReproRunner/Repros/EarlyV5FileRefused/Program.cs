using System.IO.Compression;
using System.Reflection;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace EarlyV5FileRefused;

/// <summary>
/// Healthy files of LiteDB 5.0.0 to 5.0.5 could not be opened (guard: EarlyV5Files_Tests). Those releases stored
/// LIMIT_SIZE in header bytes 92 to 95, and later 5.x releases left the value there. The engine read those bytes as its
/// collation stamp and refused the file with "Database index ordering/collation differs".
///
/// EarlyV5Files.zip (LiteDB-Artifacts) was written by the released packages, see tools/EarlyV5Fixture: v500.db by 5.0.0,
/// limit.db by 5.0.5 with a limit of 100 MiB, continued.db by 5.0.5 and then 5.0.21.
///
/// Exit code 0: the defect reproduced (the known-bad LiteDB must do this). Exit code 1: the fixed
/// behavior was verified in full (the candidate must do this). Exit code 2: anything else.
/// </summary>
internal static class Program
{
    private const int Reproduced = 0;
    private const int Fixed = 1;
    private const int Inconclusive = 2;
    private const string Defect = "index ordering/collation differs";

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = Path.Combine(context.SharedDatabaseRoot ?? Path.GetTempPath(), "EarlyV5FileRefused-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var engine = typeof(LiteDatabase).Assembly;
        host.SendLog($"LiteDB {engine.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion} loaded from {engine.Location}");
        // A development prerelease build (LITEDB_PREDEV) refuses to open files until this is acknowledged.
        engine.GetType("LiteDB.LiteDBPragmas")?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        try
        {
            var (code, summary) = Run(host, Path.Combine(directory, "early.db"));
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

    private static (int Code, string Summary) Run(ReproHostClient host, string path)
    {
        var refused = 0;
        var files = new[] { ("v500.db", 40), ("limit.db", 40), ("continued.db", 60) };
        foreach (var (entry, count) in files)
        {
            File.WriteAllBytes(path, Fixture("EarlyV5Files.zip", entry));
            var header = File.ReadAllBytes(path);
            Require(header[59] == 8 && BitConverter.ToInt32(header, 92) != 0, $"{entry} is not an early v5 file");

            try
            {
                using var db = new LiteDatabase(path);
                Verify(db, entry, count);
            }
            catch (LiteException error) when (error.Message.Contains(Defect))
            {
                host.SendLog($"{entry} was refused: {error.Message}");
                refused++;
                continue;
            }

            using (var db = new LiteDatabase(path)) Verify(db, entry + " (reopened)", count);
        }

        if (refused == files.Length) return (Reproduced, $"REPRODUCED: healthy files of 5.0.0 to 5.0.5 are refused: {Defect}");
        Require(refused == 0, $"{refused} of {files.Length} files were refused");
        return (Fixed, "FIXED: healthy files of 5.0.0 to 5.0.5 open with every document and index entry");
    }

    private static void Verify(LiteDatabase db, string entry, int count)
    {
        var rows = db.GetCollection("rows");
        Require(rows.Count() == count, $"{entry} holds {rows.Count()} documents, expected {count}");
        for (var id = 1; id <= count; id++)
        {
            Require(rows.FindById(id)?["name"] == "row" + id, $"{entry}: document {id} is missing or wrong");
            Require(rows.Find(Query.EQ("n", 41 - id)).Single()["_id"] == id, $"{entry}: index n does not find document {id}");
            Require(rows.Find(Query.EQ("UPPER($.name)", "ROW" + id)).Single()["_id"] == id, $"{entry}: index upper does not find document {id}");
        }
    }

    private static byte[] Fixture(string archive, string entry)
    {
        // LiteDB-Artifacts compatibility/fixtures, hash-verified ($LITEDB_ARTIFACTS_DIR, cache or download).
        using var zip = ZipFile.OpenRead(LiteDB.Tests.ArtifactFixtures.Path(archive));
        using var source = (zip.GetEntry(entry) ?? throw new InvalidOperationException($"{archive} has no {entry}")).Open();
        using var bytes = new MemoryStream();
        source.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
