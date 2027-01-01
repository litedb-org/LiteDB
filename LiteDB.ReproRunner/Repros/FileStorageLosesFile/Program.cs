using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace FileStorageLosesFile;

/// <summary>
/// A refused replacement loses the old content of a file, and a file with the id 0 is stored under another id.
/// Every case must show its bug (exit 0, the known-bad engine) or none may (exit 10, the fix). A mix exits 2.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = context.SharedDatabaseRoot
            ?? Path.Combine(Path.GetTempPath(), "FileStorageLosesFile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            // A development prerelease build refuses to open files until this is acknowledged.
            typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
                ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

            var results = new List<bool>();
            foreach (var (name, reproduce) in Cases())
            {
                var shown = reproduce(Path.Combine(directory, name + ".db"));
                Console.WriteLine(name + ": " + (shown ? "bug" : "fixed"));
                results.Add(shown);
            }
            if (results.Distinct().Count() != 1) throw new InvalidOperationException("Only some of the cases show their bug.");
            host.SendResult(results[0], results[0] ? "The bugs reproduced." : "The bugs did not reproduce.");
            Console.WriteLine(results[0] ? "REPRODUCED: every case shows its bug." : "FIXED: no case shows its bug.");
            return results[0] ? 0 : 10;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 2;
        }
    }

    private static IEnumerable<(string, Func<string, bool>)> Cases() => new (string, Func<string, bool>)[]
    {
        ("open-write", LosesContent),
        ("id-zero", path => LosesId(path, 0)),
        ("id-empty-guid", path => LosesId(path, Guid.Empty))
    };

    private static bool LosesContent(string path)
    {
        using var db = new LiteDatabase(path);
        var content = Enumerable.Range(0, 600_000).Select(x => (byte)x).ToArray();
        db.FileStorage.Upload("file", "old.bin", new MemoryStream(content));
        try
        {
            using (var writer = db.FileStorage.OpenWrite("file", "new.bin", new BsonDocument { ["a\0b"] = 1 })) writer.WriteByte(1);
            throw new InvalidOperationException("The metadata was accepted.");
        }
        catch (LiteException refused) { Console.WriteLine("Refused: " + refused.Message); }

        try
        {
            var read = new MemoryStream();
            db.FileStorage.Download("file", read);
            if (!read.ToArray().SequenceEqual(content)) throw new InvalidOperationException("The content changed.");
            return false;
        }
        catch (LiteException lost)
        {
            Console.WriteLine("Lost: " + lost.Message);
            return true;
        }
    }

    private static bool LosesId<T>(string path, T id)
    {
        using var db = new LiteDatabase(path);
        var storage = db.GetStorage<T>();
        storage.Upload(id, "file.bin", new MemoryStream(new byte[] { 1, 2, 3 }));
        if (storage.FindById(id) == null)
        {
            Console.WriteLine("Stored as: " + db.GetCollection("_files").FindAll().Single()["_id"].ToString());
            return true;
        }
        var read = new MemoryStream();
        storage.Download(id, read);
        if (!read.ToArray().SequenceEqual(new byte[] { 1, 2, 3 })) throw new InvalidOperationException("The content changed.");
        return false;
    }
}
