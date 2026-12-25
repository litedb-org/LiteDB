using System.Runtime.InteropServices;
using System.Text;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3230_LogFileRights;

/// <summary>
/// Repro of PR #3230. Exit code 0: others may read the log of a 0600 database, which the known-bad LiteDB must
/// show. Exit code 2: the log and the rebuilt data file are 0600, which the fixed source must show. Exit code 1:
/// anything else.
/// </summary>
internal static class Program
{
    private const int Reproduced = 0, Inconclusive = 1, Fixed = 2;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OthersRead = UnixFileMode.OtherRead;
    private const string Marker = "a-private-text-in-the-log";

    [DllImport("libc", EntryPoint = "umask")]
    private static extern uint SetUmask(uint mask);

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var directory = Path.Combine(Path.GetTempPath(), "Issue_3230_LogFileRights-" + Guid.NewGuid().ToString("N"));
        // A development prerelease build refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        try
        {
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The defect is Unix-only.");
            SetUmask(0x12); // 022
            Directory.CreateDirectory(directory);
            var (code, summary) = Run(Path.Combine(directory, "repro.db"));
            host.SendLog(summary);
            host.SendResult(code == Reproduced, summary);
            return code;
        }
        catch (Exception error)
        {
            host.SendResult(false, "INCONCLUSIVE: " + error.Message, new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return Inconclusive;
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private static (int Code, string Summary) Run(string path)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var log = Path.Combine(Path.GetDirectoryName(path)!, "repro-log.db");
        using (new LiteDatabase(path)) { }
        File.SetUnixFileMode(path, Private);

        UnixFileMode logMode, rebuiltMode;
        using (var db = new LiteDatabase(path))
        {
            db.CheckpointSize = 0; // keep the commit in the log
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["text"] = Marker });
            logMode = File.GetUnixFileMode(log);
            using var reader = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bytes = new byte[reader.Length];
            reader.ReadExactly(bytes);
            Require(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Marker)) >= 0, "the log does not hold the document");
        }
        using (var db = new LiteDatabase(path))
        {
            db.Rebuild();
            Require(db.GetCollection("docs").Count() == 1, "the rebuilt database lost the document");
        }
        rebuiltMode = File.GetUnixFileMode(path);

        var modes = $"log {Convert.ToString((int)logMode, 8)}, data file after a rebuild {Convert.ToString((int)rebuiltMode, 8)}";
        if ((logMode & OthersRead) != 0) return (Reproduced, "REPRODUCED: others may read the log of a database of mode 600: " + modes);
        Require(logMode == Private && rebuiltMode == Private, "unexpected modes: " + modes);
        return (Fixed, "FIXED: only the owner may read the files: " + modes);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
