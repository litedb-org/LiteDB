using System.Diagnostics.Tracing;
using System.Reflection;
using LiteDB;
using LiteDB.Engine;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3047_SilentFailedClose;

/// <summary>
/// The final checkpoint of Dispose fails, because the data file cannot grow. Dispose returned normally and
/// nothing said that the data file alone is not the whole database (#3047). Fixed: Dispose still returns
/// normally and raises the event CloseFailed.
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
        using var data = new FullDisk();
        using var log = new MemoryStream();
        using var events = new Events();
        const int count = 20;
        var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log }));
        var rows = db.GetCollection("rows");
        for (var id = 1; id <= count; id++)
            rows.Insert(new BsonDocument { ["_id"] = id, ["text"] = new string('x', 6000) });
        // The documents are in the log. From now on the disk of the data file is full.
        data.Limit = data.Length;
        db.Dispose();
        Require(data.Refused > 0, "Dispose never needed space in the data file");
        host.SendLog($"Dispose returned after {data.Refused} refused write(s); reports: {string.Join(" | ", events.Reports)}");

        var alone = Count(data, new MemoryStream());
        var both = Count(data, log);
        host.SendLog($"The data file alone has {alone} of {count} documents, both files together have {both}");
        Require(both == count, "the documents are not complete in both files together");
        Require(alone < count, "the data file alone is complete, so the close did not fail");

        if (events.Reports.Count == 0)
            return (Reproduced, $"REPRODUCED: Dispose returned normally and reported nothing, but the data file alone misses documents ({alone} of {count})");

        Require(events.Reports.Count == 1 && events.Reports[0].StartsWith("CloseFailed") &&
            events.Reports[0].Contains(DiskFull) && events.Reports[0].EndsWith("kept"), "the close was reported in another way");
        return (Fixed, "FIXED: Dispose returned normally and reported the failed close once, and both files together have every document");
    }

    private static int Count(MemoryStream data, MemoryStream log)
    {
        using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = Copy(data), LogStream = Copy(log) }));
        return db.GetCollection("rows").Count();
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

    /// <summary>A file on a disk that has no room beyond <see cref="Limit"/>.</summary>
    private sealed class FullDisk : MemoryStream
    {
        public long Limit { get; set; } = long.MaxValue;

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
            if (end <= this.Limit) return;
            this.Refused++;
            throw new IOException(DiskFull);
        }
    }

    /// <summary>Everything LiteDB reports on its event sources, whatever they are called.</summary>
    private sealed class Events : EventListener
    {
        public List<string> Reports { get; } = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name.StartsWith("LiteDB")) this.EnableEvents(source, EventLevel.Warning);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            lock (this.Reports) this.Reports.Add(e.EventName + ": " + string.Join(", ", e.Payload ?? new([])));
        }
    }
}
