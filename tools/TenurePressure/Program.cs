#nullable enable
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LiteDB;

// p3-tenure-pressure: one writer W (2,000 timed inserts on one retained Shared LiteDatabase) next to a peer P.
// Arguments: mode root lib peer requests [worker]
//   mode: seed | writer | verify      lib: label of the library this binary was built against
//   peer: none | open-never-read | open-idle | cursor (one long snapshot) | reader (Count) | point-reader (FindById)
//         | writer (inserts on its own period) | alternate (W and P insert in strict alternation)
//         | lease (reads that each hold a snapshot for TENURE_LEASE_HOLD_MS and compare what they see with the
//           commits W had acknowledged before the read began) | lease-control (the same comparison made against
//           a snapshot that is deliberately older than the acknowledgements: the check must fire)
//   TENURE_PEER_PERIOD_MS (default 50, 0 = tight loop), TENURE_WRITER_PERIOD_MS (default 0)
// One source for every library (5.0.21 NuGet, dev, phase2, phase3, instrumented): optional settings and the
// instrumentation counters are reached through reflection, so nothing here depends on one library's surface.
var smoke = Environment.GetEnvironmentVariable("BENCHMARK_SMOKE") == "1";
if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" && !smoke)
    throw new InvalidOperationException("Measurements run only on GitHub CI.");
if (typeof(LiteDatabase).Assembly.GetType("LiteDB.Engine.LiteEngine")!
    .GetMethod("GetMonitor", BindingFlags.Instance | BindingFlags.NonPublic) != null)
    throw new InvalidOperationException("Production library required.");
var mode = args[0];
var root = Path.GetFullPath(args[1]);
var lib = args[2];
var peer = args[3];
var requests = int.Parse(args[4]);
var peerPeriod = int.Parse(Environment.GetEnvironmentVariable("TENURE_PEER_PERIOD_MS") ?? "50");
// A sparse writer: untimed pause between W's timed inserts (0 = tight loop).
var writerPeriod = int.Parse(Environment.GetEnvironmentVariable("TENURE_WRITER_PERIOD_MS") ?? "0");
// W stops after this many seconds even if it has not done all its inserts (0 = no cap). A cursor peer
// releases its snapshot at the same moment, so a library that blocks the writer under a cursor still ends.
var capSeconds = int.Parse(Environment.GetEnvironmentVariable("TENURE_CAP_SECONDS") ?? "0");
var leaseHold = int.Parse(Environment.GetEnvironmentVariable("TENURE_LEASE_HOLD_MS") ?? "20");
var turn = Path.Combine(root, "turn");
Directory.CreateDirectory(root);
var path = Path.Combine(root, "requests.db");
var done = Path.Combine(root, "done-0.json");
const int PeerBase = 1_000_000;

if (mode == "seed")
{
    Seed(path);
}
else if (mode == "verify")
{
    // One scan instead of a lookup per row: every library pays per operation in Shared mode.
    using var db = Open(path);
    var peerWrites = int.Parse(args[5]);
    var rows = db.GetCollection("docs").FindAll().ToDictionary(d => d["_id"].AsInt32, d => d);
    Require(rows.Count == 1000 + requests + peerWrites, $"row count {rows.Count} != {1000 + requests + peerWrites}");
    for (var id = 1; id <= 1000; id++)
        Require(rows.TryGetValue(id, out var seed) && seed["payload"].AsString == new string('x', 96), "seed payload");
    for (var id = 1001; id <= 1000 + requests; id++)
        Require(rows.TryGetValue(id, out var row) && row["value"].AsInt32 == id, "insert identity/value");
    for (var id = PeerBase; id < PeerBase + peerWrites; id++)
        Require(rows.TryGetValue(id, out var row) && row["value"].AsInt32 == id, "peer insert identity/value");
    File.WriteAllText(Path.Combine(root, "verified"), "ok");
}
else if (mode == "writer")
{
    var worker = int.Parse(args[5]);
    if (worker == 0)
    {
        using (var warm = Open(Seed(Path.Combine(root, "warm-0.db"))))
            for (var i = 0; i < 10; i++) Insert(warm, 5000 + i);
        using var db = Open(path);
        Require(db.GetCollection("docs").FindById(1) != null, "writer first read");
        Insert(db, 999_999); // untimed: W is the established writer before P attaches and before the barrier
        Require(db.GetCollection("docs").Delete(999_999), "writer warm delete");
        File.WriteAllText(Path.Combine(root, "ready-0"), "ready");
        using var ack = new Ack(root);
        using var held = new HeldListener();
        Barrier();
        ProbeReset();
        var all = new double[requests];
        var start = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        var completed = 0;
        var walPeak = 0L;
        for (var i = 0; i < requests && (capSeconds == 0 || clock.Elapsed.TotalSeconds < capSeconds); i++)
        {
            // Two writers alternating: W owns the even turns; the wait for the turn is not timed.
            if (peer == "alternate") WaitTurn(turn, 2 * i, null);
            var before = Stopwatch.GetTimestamp();
            Insert(db, 1001 + i);
            all[i] = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
            completed++;
            // The insert has returned: every read that begins from now on must see row 1001 + i.
            ack.Write(1001 + i);
            if (peer == "alternate") PassTurn(turn, 2 * i + 1, 0);
            if (i % 500 == 499 && File.Exists(LogPath(path))) walPeak = Math.Max(walPeak, new FileInfo(LogPath(path)).Length);
            if (writerPeriod > 0) Thread.Sleep(writerPeriod);
        }
        clock.Stop();
        var probe = ProbeSnapshot();
        var each = all.Take(completed).ToArray();
        var extra = Distribution(each);
        // Mean per 100 consecutive inserts: shows growth with the WAL and periodic checkpoints.
        extra["seriesMs"] = each.Chunk(100).Select(c => Math.Round(c.Average(), 4)).ToArray();
        extra["lastThousandMs"] = each.Skip(Math.Max(0, completed - 1000)).DefaultIfEmpty(0).Average();
        extra["firstThousandMs"] = each.Take(1000).DefaultIfEmpty(0).Average();
        extra["completed"] = completed;
        extra["capped"] = completed < requests;
        extra["probe"] = probe;
        extra["walBytesAtEnd"] = File.Exists(LogPath(path)) ? new FileInfo(LogPath(path)).Length : 0;
        extra["walBytesPeak"] = Math.Max(walPeak, File.Exists(LogPath(path)) ? new FileInfo(LogPath(path)).Length : 0);
        extra["dataBytesAtEnd"] = new FileInfo(path).Length;
        extra["walHeldEvents"] = held.Count;
        extra["walHeldFirst"] = held.First;
        extra["walHeldLast"] = held.Last;
        Write(0, clock.Elapsed.TotalMilliseconds, start, DateTime.UtcNow, extra);
    }
    else
    {
        // P attaches only after W is the established writer; W waits for ready-1 through the runner's barrier.
        WaitFor(Path.Combine(root, "ready-0"), 120);
        var start = DateTime.UtcNow;
        var each = new List<double>();
        var count = 0;
        var stale = 0;
        var damaged = 0;
        var cursorRows = -1;
        var cursorHeldSeconds = 0.0;
        using (var db = Open(path))
        {
            var col = db.GetCollection("docs");
            IEnumerator<BsonDocument>? cursor = null;
            if (peer != "open-never-read") Require(col.FindById(1) != null, "peer read");
            if (peer == "cursor")
            {
                cursor = col.FindAll().GetEnumerator(); // an open read snapshot / cursor kept for the whole sample
                Require(cursor.MoveNext(), "cursor first row");
            }
            File.WriteAllText(Path.Combine(root, "ready-1"), "ready");
            if (peer is "open-idle" or "open-never-read") WaitFor(done);
            else if (peer == "cursor")
            {
                // One long snapshot. Hold it until W is done or the cap passes, then prove it is intact:
                // exactly the 999 remaining seed rows, none of W's later inserts.
                var held = Stopwatch.StartNew();
                while (!File.Exists(done) && (capSeconds == 0 || held.Elapsed.TotalSeconds < capSeconds + 2)) Thread.Sleep(5);
                cursorHeldSeconds = held.Elapsed.TotalSeconds;
                cursorRows = 0;
                while (cursor!.MoveNext())
                {
                    cursorRows++;
                    if (cursor.Current["_id"].AsInt32 > 1000 || cursor.Current["payload"].AsString != new string('x', 96)) stale++;
                }
                if (cursorRows != 999) stale += 1000;
                cursor.Dispose(); cursor = null;
                WaitFor(done);
            }
            else if (peer == "alternate")
            {
                Barrier();
                // P owns the odd turns and stops when W is done.
                while (WaitTurn(turn, 2 * count + 1, done))
                {
                    var before = Stopwatch.GetTimestamp();
                    Insert(db, PeerBase + count);
                    each.Add(Stopwatch.GetElapsedTime(before).TotalMilliseconds);
                    count++;
                    PassTurn(turn, 2 * count, 1);
                }
            }
            else if (peer is "lease" or "lease-control")
            {
                using var ack = new Ack(root);
                Barrier();
                while (!File.Exists(done))
                {
                    // What W had acknowledged before this read began: the read may not be older.
                    var acknowledged = ack.Read();
                    var before = Stopwatch.GetTimestamp();
                    using (var newest = col.Find(Query.All(Query.Descending)).GetEnumerator())
                    {
                        Require(newest.MoveNext(), "lease first row");
                        var top = newest.Current["_id"].AsInt32;
                        each.Add(Stopwatch.GetElapsedTime(before).TotalMilliseconds);
                        Thread.Sleep(leaseHold); // the snapshot stays open: a reader lease the writer must respect
                        // The control compares the snapshot with what was acknowledged while it was held:
                        // it is older by construction, and the comparison has to say so.
                        if (peer == "lease-control") acknowledged = ack.Read();
                        if (top < acknowledged) stale++;
                        // The snapshot itself must be whole after the hold: the rows below its newest one,
                        // in order, each with its own value.
                        for (var k = 1; k <= 64 && top - k > 1000; k++)
                        {
                            if (!newest.MoveNext() || newest.Current["_id"].AsInt32 != top - k || newest.Current["value"].AsInt32 != top - k)
                            { damaged++; break; }
                        }
                    }
                    count++;
                    if (peerPeriod > 0) Thread.Sleep(peerPeriod);
                }
            }
            else
            {
                Require(peer is "reader" or "point-reader" or "writer", "peer " + peer);
                Barrier();
                var seen = 0;
                var deadline = Stopwatch.StartNew();
                while (!File.Exists(done))
                {
                    if (deadline.Elapsed.TotalSeconds > 3600) throw new TimeoutException("writer did not finish");
                    var before = Stopwatch.GetTimestamp();
                    if (peer == "reader")
                    {
                        // Freshness evidence: the visible row count never goes backwards.
                        var now = col.Count();
                        if (now < seen) stale++;
                        seen = now;
                    }
                    else if (peer == "point-reader")
                        Require(col.FindById(1 + count % 1000) != null, "peer point read");
                    else Insert(db, PeerBase + count);
                    each.Add(Stopwatch.GetElapsedTime(before).TotalMilliseconds);
                    count++;
                    if (peerPeriod > 0) Thread.Sleep(peerPeriod);
                }
                if (peer == "reader")
                {
                    // W has returned from its last insert: the next read must see every one of them.
                    var final = col.Count();
                    var written = System.Text.Json.JsonDocument.Parse(File.ReadAllText(done)).RootElement.GetProperty("completed").GetInt32();
                    if (final != 1000 + written) stale += 1000;
                }
            }
            cursor?.Dispose();
        }
        var extra = each.Count == 0 ? new Dictionary<string, object>() : Distribution(each.ToArray());
        extra["peerRequests"] = count;
        extra["peerWrites"] = peer is "writer" or "alternate" ? count : 0;
        extra["cursorRows"] = cursorRows;
        extra["cursorHeldSeconds"] = cursorHeldSeconds;
        extra["peerStale"] = stale;
        extra["peerDamaged"] = damaged;
        extra["peer"] = peer;
        extra["probe"] = ProbeSnapshot();
        Write(1, 0, start, DateTime.UtcNow, extra);
    }
}
else if (mode == "worker")
{
    // Four processes, one request = open a Shared LiteDatabase, work, dispose (the S0 "four" cells).
    // args[3] is the scenario (read | insert | mixed); requests are per process.
    var worker = int.Parse(args[5]);
    using (var warm = Open(Seed(Path.Combine(root, $"warm-{worker}.db"))))
        Insert(warm, 5000);
    for (var i = 0; i < 10; i++)
        using (var db = Open(Path.Combine(root, $"warm-{worker}.db"))) Request(db, peer, 0, 0, 10 + i);
    File.WriteAllText(Path.Combine(root, $"ready-{worker}"), "ready");
    Barrier();
    var start = DateTime.UtcNow;
    var clock = Stopwatch.StartNew();
    for (var i = 0; i < requests; i++)
        using (var db = Open(path)) Request(db, peer, worker, requests, i);
    clock.Stop();
    Write(worker, clock.Elapsed.TotalMilliseconds, start, DateTime.UtcNow, new());
}
else if (mode == "verify4")
{
    var workers = int.Parse(args[5]);
    using var db = Open(path);
    var col = db.GetCollection("docs");
    Require(col.Count() == 1000 + (peer == "insert" ? workers * requests : 0), "row count " + col.Count());
    for (var id = 1; id <= 1000; id++)
        Require(col.FindById(id)["value"].AsInt32 == (peer == "mixed" && id <= workers ? requests : 0), "update value");
    if (peer == "insert")
        for (var id = 1001; id <= 1000 + workers * requests; id++)
            Require(col.FindById(id)?["value"].AsInt32 == id, "insert identity/value");
    File.WriteAllText(Path.Combine(root, "verified"), "ok");
}
else throw new ArgumentException("mode");

static void Request(LiteDatabase db, string scenario, int slot, int perSlot, int iteration)
{
    var col = db.GetCollection("docs");
    if (scenario == "read")
        Require(col.FindById(100 + (iteration + slot) % 900)?["value"].AsInt32 == 0, "point read");
    else if (scenario == "insert")
    {
        var id = perSlot == 0 ? 6000 + iteration : 1001 + slot * perSlot + iteration;
        Require(col.Insert(new BsonDocument { ["_id"] = id, ["value"] = id }).AsInt32 == id, "insert");
    }
    else if (scenario == "mixed")
    {
        for (var id = 1; id <= 10; id++)
            Require(col.FindById(id)?["payload"].AsString == new string('x', 96), "mixed read");
        // Each slot owns one update row.
        Require(col.Update(new BsonDocument { ["_id"] = slot + 1, ["value"] = iteration + 1, ["payload"] = new string('x', 96) }), "update");
    }
    else throw new ArgumentException("scenario " + scenario);
}

void Barrier()
{
    WaitFor(Path.Combine(root, "go"), 180);
    var release = DateTime.Parse(File.ReadAllText(Path.Combine(root, "go")), null,
        System.Globalization.DateTimeStyles.RoundtripKind);
    while (DateTime.UtcNow < release) Thread.SpinWait(100);
}

static void Insert(LiteDatabase db, int id) =>
    Require(db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = id, ["value"] = id }).AsInt32 == id, "insert");

static string LogPath(string file) => Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file) + "-log" + Path.GetExtension(file));

void Write(int worker, double milliseconds, DateTime start, DateTime end, Dictionary<string, object> extra)
{
    var assembly = typeof(LiteDatabase).Assembly;
    var row = new Dictionary<string, object?>
    {
        ["worker"] = worker, ["requests"] = requests, ["lib"] = lib, ["peer"] = peer,
        ["milliseconds"] = milliseconds, ["start"] = start, ["end"] = end, ["smoke"] = smoke,
        ["runtime"] = RuntimeInformation.FrameworkDescription, ["framework"] = AppContext.TargetFrameworkName,
        ["os"] = RuntimeInformation.OSDescription, ["architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
        ["processorCount"] = Environment.ProcessorCount,
        ["assemblyVersion"] = assembly.GetName().Version!.ToString(),
        ["assemblyInformational"] = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        ["assemblySha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location))),
        ["settings"] = Settings(), ["probeEnv"] = Environment.GetEnvironmentVariable("LITEDB_PROBE"),
        ["harnessCommit"] = Environment.GetEnvironmentVariable("BENCHMARK_HARNESS_SHA"),
        ["tieredCompilation"] = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
    };
    foreach (var pair in extra) row[pair.Key] = pair.Value;
    var target = Path.Combine(root, $"done-{worker}.json");
    File.WriteAllText(target + ".tmp", System.Text.Json.JsonSerializer.Serialize(row));
    File.Move(target + ".tmp", target);
}

static Dictionary<string, object> Distribution(double[] each)
{
    var sorted = each.OrderBy(v => v).ToArray();
    double At(double q) => sorted[Math.Min(sorted.Length - 1, (int)(q * sorted.Length))];
    return new() { ["meanMs"] = each.Average(), ["medianMs"] = At(.5), ["p90Ms"] = At(.9), ["p99Ms"] = At(.99), ["maxMs"] = sorted[^1], ["samples"] = each.Length };
}

// Wait until the turn file holds this turn. With a stop file: false once it exists.
static bool WaitTurn(string file, int turn, string? stop)
{
    var clock = Stopwatch.StartNew();
    while (true)
    {
        try { if (int.Parse(File.ReadAllText(file)) == turn) return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { }
        if (stop != null && File.Exists(stop)) return false;
        if (clock.Elapsed.TotalSeconds > 3600) throw new TimeoutException("turn " + turn);
        Thread.Sleep(1);
    }
}

static void PassTurn(string file, int turn, int slot)
{
    var temp = $"{file}.{slot}";
    File.WriteAllText(temp, turn.ToString());
    var clock = Stopwatch.StartNew();
    while (true)
    {
        try { File.Move(temp, file, true); return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (clock.Elapsed.TotalSeconds > 60) throw;
            Thread.Sleep(1);
        }
    }
}

static void WaitFor(string file, int seconds = 3600)
{
    var clock = Stopwatch.StartNew();
    while (!File.Exists(file))
    {
        if (clock.Elapsed.TotalSeconds > seconds) throw new TimeoutException("waiting for " + Path.GetFileName(file));
        Thread.Sleep(1);
    }
}

// Instrumented libraries expose LiteDB.Utils.TenureProbe (scratch-branch only); others report nothing.
static Dictionary<string, double[]>? ProbeSnapshot() =>
    (Dictionary<string, double[]>?)typeof(LiteDatabase).Assembly.GetType("LiteDB.Utils.TenureProbe")
        ?.GetMethod("Snapshot", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.Invoke(null, null);

static void ProbeReset() => typeof(LiteDatabase).Assembly.GetType("LiteDB.Utils.TenureProbe")
    ?.GetMethod("Reset", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.Invoke(null, null);

static ConnectionString Connection(string filename)
{
    var connection = new ConnectionString { Filename = filename, Connection = ConnectionType.Shared,
        Collation = new Collation(127, System.Globalization.CompareOptions.Ordinal) };
    // TENURE_ONE_FILE=1|0 forces the one-file protocol on libraries that have the switch (phase2: opt-in).
    var oneFile = Environment.GetEnvironmentVariable("TENURE_ONE_FILE");
    var property = typeof(ConnectionString).GetProperty("SharedOneFile");
    if (oneFile != null)
    {
        Require(property != null, "library has no SharedOneFile switch");
        property!.SetValue(connection, oneFile == "1");
    }
    // TENURE_DURABLE=0 opts out of per-commit syncs where the library has the switch (5.0.21 never syncs).
    if (Environment.GetEnvironmentVariable("TENURE_DURABLE") == "0")
        typeof(ConnectionString).GetProperty("DurableCommits")!.SetValue(connection, false);
    return connection;
}

static Dictionary<string, object?> Settings()
{
    var connection = Connection("x.db");
    return new[] { "SharedOneFile", "DurableCommits", "SharedLinger" }.ToDictionary(n => n,
        n => typeof(ConnectionString).GetProperty(n)?.GetValue(connection));
}

static LiteDatabase Open(string filename) => new LiteDatabase(Connection(filename));

static string Seed(string filename)
{
    using var db = Open(filename);
    Require(db.CheckpointSize == 1000, "default checkpoint");
    Require(db.GetCollection("docs").Insert(Enumerable.Range(1, 1000).Select(id => new BsonDocument
    {
        ["_id"] = id, ["value"] = 0, ["payload"] = new string('x', 96)
    })) == 1000, "seed count");
    return filename;
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// The highest row id W has been told is committed, shared through a mapped file: a store, not a syscall.
sealed class Ack : IDisposable
{
    private readonly FileStream _file;
    private readonly System.IO.MemoryMappedFiles.MemoryMappedFile _map;
    private readonly System.IO.MemoryMappedFiles.MemoryMappedViewAccessor _view;

    public Ack(string root)
    {
        _file = new FileStream(Path.Combine(root, "ack.bin"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        if (_file.Length < 8) _file.SetLength(8);
        _map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(_file, null, 8,
            System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        _view = _map.CreateViewAccessor(0, 8);
    }

    public void Write(long value) { _view.Write(0, value); Thread.MemoryBarrier(); }
    public long Read() { Thread.MemoryBarrier(); return _view.ReadInt64(0); }
    public void Dispose() { _view.Dispose(); _map.Dispose(); _file.Dispose(); }
}

// Counts event 3 (WalHeldByReader) of the LiteDB.Shared event source in this process, where the library has it.
sealed class HeldListener : System.Diagnostics.Tracing.EventListener
{
    private int _count;
    private string? _first, _last;
    public int Count => Volatile.Read(ref _count);
    public string? First => _first;
    public string? Last => _last;

    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        if (source.Name == "LiteDB.Shared") EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Warning);
    }

    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs data)
    {
        if (data.EventId != 3 || data.Payload == null) return;
        var text = string.Join(" ", data.Payload.Skip(1).Select(v => v?.ToString()));
        Interlocked.Increment(ref _count);
        _first ??= text;
        _last = text;
    }
}
