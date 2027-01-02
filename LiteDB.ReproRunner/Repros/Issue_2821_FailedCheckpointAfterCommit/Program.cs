using System.Reflection;
using LiteDB;
using LiteDB.Engine;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_2821_FailedCheckpointAfterCommit;

/// <summary>
/// The automatic checkpoint runs inside the write call, after the commit is saved in the log. When the data
/// file cannot grow, the checkpoint fails and the insert threw, although a reopen finds its document (#2821).
/// Fixed: the insert reports its saved commit, and the next call reports the failure.
///
/// Exit code 0: the defect reproduced (the known-bad LiteDB must do this). Exit code 1: the fixed
/// behavior was verified in full (the candidate must do this). Exit code 2: anything else.
/// </summary>
internal static class Program
{
    private const int Reproduced = 0;
    private const int Fixed = 1;
    private const int Inconclusive = 2;
    private const int PageSize = 8192;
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
        using var data = new FullDisk(12 * PageSize);
        using var log = new MemoryStream();
        var saved = new List<int>();
        Exception? failure = null;
        var failedCheckpoint = 0;
        var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log }));
        try
        {
            db.CheckpointSize = 5;
            var rows = db.GetCollection("rows");
            for (var id = 1; id <= 200 && failure == null; id++)
            {
                try
                {
                    rows.Insert(new BsonDocument { ["_id"] = id, ["text"] = new string('x', 6000) });
                    saved.Add(id);
                    if (data.Refused > 0 && failedCheckpoint == 0) failedCheckpoint = id;
                }
                catch (Exception error) { failure = error; }
            }
        }
        finally
        {
            // The engine may already be closed by its failure; the files are what counts.
            try { db.Dispose(); } catch (Exception error) { host.SendLog($"Dispose: {error.Message}"); }
        }

        Require(failure != null && data.Refused > 0, "the data file never ran out of space");
        Require(failure!.ToString().Contains(DiskFull), $"an insert failed for another reason: {failure}");
        var failed = saved.Count + 1;
        host.SendLog($"{saved.Count} inserts returned; insert {failed} threw {failure.GetType().Name}: {failure.Message}");

        using var reopened = new LiteDatabase(new LiteEngine(new EngineSettings
        {
            DataStream = Copy(data), LogStream = Copy(log)
        }));
        var found = reopened.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();
        host.SendLog($"A reopen found {found.Length} documents");
        Require(saved.All(found.Contains), "an insert that returned is missing after the reopen");

        if (found.Contains(failed))
        {
            return (Reproduced, "REPRODUCED: the insert threw because the checkpoint after its commit found no space, " +
                $"but a reopen found its document (_id {failed}: {failure.Message})");
        }

        Require(found.SequenceEqual(saved), "the reopen found other documents than the inserts that returned");
        Require(failedCheckpoint == saved.Count, $"the checkpoint failed in insert {failedCheckpoint}, but insert {failed} reported it");
        return (Fixed, "FIXED: every insert that returned is there after a reopen, the one that threw is not, " +
            $"and the call after the failed checkpoint reported the full disk ({saved.Count} documents)");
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

    /// <summary>A file on a disk that has no room beyond a limit.</summary>
    private sealed class FullDisk(long limit) : MemoryStream
    {
        public int Refused { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            this.Require(this.Position + count);
            base.Write(buffer, offset, count);
        }

        public override void SetLength(long value)
        {
            this.Require(value);
            base.SetLength(value);
        }

        private void Require(long end)
        {
            if (end <= limit) return;
            this.Refused++;
            throw new IOException(DiskFull);
        }
    }
}
