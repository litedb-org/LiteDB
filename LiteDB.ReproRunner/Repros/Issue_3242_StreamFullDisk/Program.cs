using System.Reflection;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3242_StreamFullDisk;

/// <summary>
/// <c>new LiteDatabase(stream)</c> without a log stream keeps its log in memory and copies every commit into the
/// caller's stream. When the disk filled up during that copy, some pages were already overwritten and nothing
/// could finish or undo the copy: the refused insert had destroyed the whole database. 5.0.21 has the defect too, at its close.
/// Fixed: the copy gets its space first, so a full disk refuses the insert and every earlier commit stays.
///
/// Exit code 0: the defect reproduced (the known-bad LiteDB must do this). Exit code 1: the fixed
/// behavior was verified in full (the candidate must do this). Exit code 2: anything else.
/// </summary>
internal static class Program
{
    private const int Reproduced = 0;
    private const int Fixed = 1;
    private const int Inconclusive = 2;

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
        using var disk = new Disk(Array.Empty<byte>());
        using (var db = new LiteDatabase(disk)) db.GetCollection("rows").Insert(Enumerable.Range(1, 50).Select(Row));
        var original = disk.ToArray();
        Require(Read(original) == null, "the healthy database does not read back");

        // One insert of a small document, which changes pages of the file, and a large one, which adds pages.
        // With this much free space it fails at a different page each time.
        int refused = 0, destroyed = 0;
        string? first = null;
        for (var free = 0; free < 6 * 8192; free += 8192)
        {
            using var full = new Disk(original) { Space = original.Length + free };
            try
            {
                using var db = new LiteDatabase(full);
                db.GetCollection("rows").Insert(new[] { Row(101), Row(102) });
                continue;
            }
            catch (IOException) { refused++; }
            // The disk has space again: does the database still have its 50 documents, and only those?
            var damage = Read(full.ToArray());
            host.SendLog($"{free} bytes free: insert refused; after the disk has space again: {damage ?? "all 50 documents"}");
            if (damage == null) continue;
            destroyed++;
            first ??= damage;
        }
        Require(refused > 1, $"only {refused} inserts were refused");
        return destroyed > 0
            ? (Reproduced, $"REPRODUCED: an insert refused by a full disk destroyed the database ({destroyed} of {refused}): {first}")
            : (Fixed, $"FIXED: after every insert refused by a full disk ({refused}) the database has all earlier documents and takes new ones");
    }

    /// <summary>Null when the database has the 50 documents and takes another one; else what is wrong.</summary>
    private static string? Read(byte[] bytes)
    {
        try
        {
            using var stream = new Disk(bytes);
            using (var db = new LiteDatabase(stream))
            {
                var rows = db.GetCollection("rows");
                var ids = rows.FindAll().Where(x => x["pad"].AsString == Row(x["_id"].AsInt32)["pad"].AsString).Select(x => x["_id"].AsInt32).OrderBy(x => x);
                if (!ids.SequenceEqual(Enumerable.Range(1, 50))) return "documents are missing or wrong";
                rows.Insert(Row(200));
            }
            using (var db = new LiteDatabase(stream)) return db.GetCollection("rows").Count() == 51 ? null : "a later insert is missing";
        }
        catch (Exception error)
        {
            return $"{error.GetType().Name}: {error.Message}";
        }
    }

    private static BsonDocument Row(int id) => new() { ["_id"] = id, ["pad"] = new string('x', id % 2 == 1 ? 10 : 20000 + id) };

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>A disk with room for a number of bytes. A write that does not fit writes what fits and fails.</summary>
    private sealed class Disk : Stream
    {
        private readonly MemoryStream _bytes = new();
        internal long Space = long.MaxValue;

        internal Disk(byte[] bytes)
        {
            _bytes.Write(bytes, 0, bytes.Length);
            _bytes.Position = 0;
        }

        internal byte[] ToArray() => _bytes.ToArray();
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _bytes.Length;
        public override long Position { get => _bytes.Position; set => _bytes.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _bytes.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _bytes.Seek(offset, origin);
        public override void SetLength(long value) => _bytes.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            var fits = (int)Math.Max(0, Math.Min(count, Space - _bytes.Position));
            _bytes.Write(buffer, offset, fits);
            if (fits < count) throw new IOException("No space left on device");
        }
    }
}
