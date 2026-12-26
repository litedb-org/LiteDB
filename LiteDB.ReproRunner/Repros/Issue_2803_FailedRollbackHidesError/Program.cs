using System.Reflection;
using LiteDB;
using LiteDB.Engine;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_2803_FailedRollbackHidesError;

/// <summary>
/// An insert fails with a duplicate key, and the disk has no room for the rollback either. The insert threw
/// only the rollback's error: nothing said why the statement failed (#2803). Fixed: it throws the duplicate
/// key, which carries the rollback's error, and the next call reports the full disk.
///
/// Exit code 0: the defect reproduced (the known-bad LiteDB must do this). Exit code 1: the fixed
/// behavior was verified in full (the candidate must do this). Exit code 2: anything else.
/// </summary>
internal static class Program
{
    private const int Reproduced = 0;
    private const int Fixed = 1;
    private const int Inconclusive = 2;
    private const string DiskFull = "No space left on device";

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var engine = typeof(LiteDatabase).Assembly;
        host.SendLog($"LiteDB {engine.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion} loaded from {engine.Location}");
        // A development prerelease build (LITEDB_PREDEV) refuses to open files until this is acknowledged.
        engine.GetType("LiteDB.LiteDBPragmas")?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        try
        {
            var (code, summary) = Run(host);
            host.SendResult(code == Reproduced, summary);
            return code;
        }
        catch (Exception error)
        {
            host.SendResult(false, $"INCONCLUSIVE: {error.GetType().Name}: {error.Message}", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return Inconclusive;
        }
    }

    private static (int Code, string Summary) Run(ReproHostClient host)
    {
        using var data = new MemoryStream();
        using var log = new FullDisk();
        Exception? failure;
        Exception? next;
        var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log }));
        try
        {
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["text"] = "saved" });
            failure = Catch(() => rows.Insert(DuplicateOnAFullDisk(log)));
            next = Catch(() => rows.Count());
        }
        finally
        {
            // The engine may already be closed by its failure; the files are what counts.
            try { db.Dispose(); } catch (Exception error) { host.SendLog($"Dispose: {error.Message}"); }
        }

        Require(log.Refused > 0, "the rollback never wrote to the full disk");
        Require(failure != null, "the insert of a duplicate key succeeded");
        host.SendLog($"The insert threw {failure!.GetType().Name}: {failure.Message}");
        host.SendLog($"The next call threw {next?.GetType().Name}: {next?.Message}");

        using (var reopened = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = Copy(data), LogStream = Copy(log) })))
        {
            var found = reopened.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).ToArray();
            Require(found.SequenceEqual([1]), "the reopen found other documents than the saved one");
        }

        var everything = failure + string.Concat(failure.Data.Values.Cast<object?>());
        Require(everything.Contains(DiskFull), $"the insert says nothing about the full disk: {everything}");
        if (!everything.Contains("duplicate key", StringComparison.OrdinalIgnoreCase))
        {
            return (Reproduced, "REPRODUCED: the insert of a duplicate key reports only the failed rollback, " +
                $"and nothing it throws names the duplicate key ({failure.Message})");
        }

        Require(failure is LiteException { ErrorCode: LiteException.INDEX_DUPLICATE_KEY }, $"the insert threw another error: {failure}");
        Require(next != null && next.ToString().Contains(DiskFull), $"the next call hides the full disk: {next}");
        return (Fixed, "FIXED: the insert throws the duplicate key and carries the error of the failed rollback, " +
            "the next call reports the full disk, and a reopen finds only the saved document");
    }

    private static IEnumerable<BsonDocument> DuplicateOnAFullDisk(FullDisk disk)
    {
        // New pages, which the rollback has to give back.
        yield return new BsonDocument { ["_id"] = 2, ["text"] = new string('x', 20000) };
        disk.Full = true;
        yield return new BsonDocument { ["_id"] = 1 };
    }

    private static Exception? Catch(Action action)
    {
        try { action(); return null; }
        catch (Exception error) { return error; }
    }

    private static MemoryStream Copy(MemoryStream source)
    {
        var copy = new MemoryStream();
        copy.Write(source.ToArray());
        copy.Position = 0;
        return copy;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>A file on a disk that is full from some moment on.</summary>
    private sealed class FullDisk : MemoryStream
    {
        public bool Full { get; set; }

        public int Refused { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            this.Require();
            base.Write(buffer, offset, count);
        }

        public override void SetLength(long value)
        {
            if (value > this.Length) this.Require();
            base.SetLength(value);
        }

        private void Require()
        {
            if (!this.Full) return;
            this.Refused++;
            throw new IOException(DiskFull);
        }
    }
}
