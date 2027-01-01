using System;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3283_FileRecordAndContentOfTwoVersions;

/// <summary>
/// A file replaced between the first reads of a transaction is returned with its old record and its new content. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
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
            ?? Path.Combine(Path.GetTempPath(), "Issue_3283_FileRecordAndContentOfTwoVersions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "REPRODUCED: the old record comes with the new content" : "FIXED: record and content are of the same version");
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
    /// Replaces a file after a transaction has read its record. Returns true when the transaction then reads the new
    /// content, false when it reads the content that belongs to the record. Any other result throws.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        using var db = new LiteDatabase(databasePath);
        db.FileStorage.Upload("file", "old.bin", Content(1));

        db.BeginTrans();
        var record = db.FileStorage.FindById("file");

        var replace = new Thread(() => db.FileStorage.Upload("file", "new.bin", Content(2)));
        replace.Start();
        replace.Join();

        var content = new MemoryStream();
        db.FileStorage.OpenRead("file").CopyTo(content);
        db.Commit();

        if (record.Filename != "old.bin" || db.FileStorage.FindById("file").Filename != "new.bin")
            throw new InvalidOperationException("The file was not replaced beside the transaction.");

        var bytes = content.ToArray();
        if (bytes.Length == 1000 && bytes.All(x => x == 2)) return true;
        if (bytes.Length == 1000 && bytes.All(x => x == 1)) return false;
        throw new InvalidOperationException("The content is neither the old nor the new one.");

        static Stream Content(byte value) => new MemoryStream(Enumerable.Repeat(value, 1000).ToArray());
    }
}
