using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using LiteDB;
using LiteDB.Tests;

// Writes <directory>/<version>-{plain,encrypted}{,-log}.db with the referenced released package.
// The files are copied while the database is open, as a killed process leaves them. No byte is
// changed afterwards. The package itself has to recover LegacyLogContent.Expected() from a copy.
internal static class Program
{
    private static void Main(string[] args)
    {
        var output = Directory.CreateDirectory(args[0]).FullName;
        var version = typeof(LiteDatabase).Assembly.GetName().Version.ToString(3);
        foreach (var password in new[] { null, LegacyLogContent.Password })
        {
            var scratch = Directory.CreateTempSubdirectory("legacy-log-").FullName;
            var live = Path.Combine(scratch, "live.db");
            var target = Path.Combine(output, version + (password == null ? "-plain" : "-encrypted") + ".db");
            var db = Open(live, password);
            db.CheckpointSize = 0;
            LegacyLogContent.WriteBase(db);
            db.Checkpoint();
            Settle(live);
            var checkpointed = File.ReadAllBytes(live);
            LegacyLogContent.WriteLog(db);
            Settle(Log(live));
            var committed = new FileInfo(Log(live)).Length;
            SpillEarly(db);
            LegacyLogContent.WriteUncommitted(db);
            Settle(Log(live));
            if (new FileInfo(Log(live)).Length <= committed) throw new Exception("The open transaction wrote nothing to the log");
            File.Copy(live, target, true);
            File.Copy(Log(live), Log(target), true);
            if (!File.ReadAllBytes(target).SequenceEqual(checkpointed)) throw new Exception("A commit reached the data file");

            var copy = Path.Combine(scratch, "copy.db");
            File.Copy(target, copy);
            File.Copy(Log(target), Log(copy));
            for (var open = 0; open < 2; open++)
            {
                using var recovered = Open(copy, password);
                var actual = LegacyLogContent.Read(recovered);
                var expected = LegacyLogContent.Expected();
                if (!actual.SequenceEqual(expected))
                    throw new Exception($"{version} reads something else:\n{string.Join("\n", actual.Except(expected).Take(9))}\nexpected\n{string.Join("\n", expected.Except(actual).Take(9))}");
            }
            foreach (var file in new[] { target, Log(target) })
                Console.WriteLine($"{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant()} {new FileInfo(file).Length} {Path.GetFileName(file)}");
        }
        // The databases are still open: a disposal would checkpoint their logs.
        Environment.Exit(0);
    }

    private static LiteDatabase Open(string file, string password) => new LiteDatabase(new ConnectionString
        { Filename = file, Password = password, Collation = Collation.Binary });

    private static string Log(string file) => file.Substring(0, file.Length - 3) + "-log.db";

    // Released packages write the log from a background queue.
    private static void Settle(string file)
    {
        for (long last = -1, length, same = 0; same < 5; last = length)
        {
            Thread.Sleep(300);
            same = (length = new FileInfo(file).Length) == last ? same + 1 : 0;
        }
    }

    // A transaction writes pages to the log before its commit once it holds 1,000 pages and the
    // engine has no more to give it (100,000 for all). Lowering both keeps the files small; the package's own code still writes the pages.
    private static void SpillEarly(LiteDatabase db)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var engine = typeof(LiteDatabase).GetField("_engine", any).GetValue(db);
        var monitor = engine.GetType().GetField("_monitor", any).GetValue(engine);
        foreach (var name in new[] { "_initialSize", "_freePages" })
            (monitor.GetType().GetField(name, any) ?? throw new MissingFieldException(name)).SetValue(monitor, 10);
    }
}
