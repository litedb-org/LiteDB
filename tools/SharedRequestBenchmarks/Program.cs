#nullable enable
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LiteDB;

// Arguments: mode root scenario slots requests config [worker]
// slots: id ranges and update rows are partitioned by slot (one per process, or one per thread).
// config: v5 | linger<ms> | anchor | anchor-ckpt | siblings | siblings-ckpt
//         | threads4-siblings-ckpt | pair-<v5|linger<ms>> | writer-<none|open-idle|request-linger<ms>> | probe-<plain|encrypted>
// S8: linger<ms> sets "shared linger" explicitly (0, 100, 250, 1000); anchor and siblings use 0.
var smoke = Environment.GetEnvironmentVariable("BENCHMARK_SMOKE") == "1";
if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" && !smoke)
    throw new InvalidOperationException("Measurements run only on GitHub CI.");
if (typeof(LiteDatabase).Assembly.GetType("LiteDB.Engine.LiteEngine")!
    .GetMethod("GetMonitor", BindingFlags.Instance | BindingFlags.NonPublic) != null)
    throw new InvalidOperationException("Production library required.");
var mode = args[0];
var root = Path.GetFullPath(args[1]);
var scenario = args[2];
var slots = int.Parse(args[3]);
var requests = int.Parse(args[4]);
var config = args[5];
var pair = config.StartsWith("pair-");
var threads = config.StartsWith("threads4-") ? 4 : 1;
var baseConfig = pair ? config[5..] : threads > 1 ? config[9..] : config;
#if DEV
Require(baseConfig != "v5", "v5 config on the candidate");
#else
Require(baseConfig == "v5", "v6 config on 5.0.21");
#endif
var linger = LingerOf(baseConfig);
var password = config == "probe-encrypted" ? "s0-probe" : null;
Directory.CreateDirectory(root);
var path = Path.Combine(root, "requests.db");
var pairIdle = 0; // pair cells: requests after which this process's participant was left idle
var pairParked = 0; // ... and held a parked connection (design 6.2)
var parkedAfterLoop = false;
// f-linger-nd: per-request latencies (timestamp pairs inside the timed span), untimed park checks after each
// request of the "one" kind, and the WAL length the seed process left (untimed, before the barrier).
var requestMs = new List<double>();
var oneParked = 0;
long seedLogBytes = -1;
if (mode == "seed")
{
    Seed(path, password);
}
else if (mode == "verify")
{
    using var db = Open(path, 0, password);
    var col = db.GetCollection("docs");
    Require(col.Count() == 1000 + (scenario == "insert" ? slots * requests : 0), "row count");
    for (var id = 1; id <= 1000; id++)
    {
        var doc = col.FindById(id);
        Require(doc != null && doc["payload"].AsString == new string('x', 96), "seed payload");
        Require(doc!["value"].AsInt32 == (scenario == "mixed" && id <= slots ? requests : 0), "update value");
    }
    if (scenario == "insert")
        for (var id = 1001; id <= 1000 + slots * requests; id++)
            Require(col.FindById(id)?["value"].AsInt32 == id, "insert identity/value");
    File.WriteAllText(Path.Combine(root, "verified"), "ok");
}
else if (mode == "worker")
{
    var worker = int.Parse(args[6]);
    var ready = new CountdownEvent(threads);
    var results = new (double ms, DateTime start, DateTime end, bool idle)[threads];
    var errors = new Exception?[threads];
    var running = Enumerable.Range(0, threads).Select(t => new Thread(() =>
    {
        try { results[t] = Measure(worker * threads + t, ready); }
        catch (Exception error)
        {
            errors[t] = error;
            try { ready.Signal(); } catch (InvalidOperationException) { } // already signalled before failing
        }
    })).ToArray();
    foreach (var thread in running) thread.Start();
    ready.Wait();
    File.WriteAllText(Path.Combine(root, $"ready-{worker}"), "ready");
    foreach (var thread in running) thread.Join();
    if (errors.FirstOrDefault(e => e != null) is { } failure) throw new AggregateException(failure);
    Write(worker, results.Average(r => r.ms), results.Min(r => r.start), results.Max(r => r.end),
        new() { ["threadMilliseconds"] = results.Select(r => r.ms).ToArray(), ["idleAfterLoop"] = results.Select(r => r.idle).ToArray(),
            ["parkedAfterLoop"] = parkedAfterLoop, ["pairIdleAfterRequest"] = pairIdle, ["pairParkedAfterRequest"] = pairParked,
            ["phases"] = Requests.Phases(), ["perRequest"] = PerRequest(), ["oneParkedAfterRequest"] = oneParked,
            ["seedLogBytes"] = seedLogBytes });
}
else if (mode == "writer")
{
    // D4: worker 0 is the writer W (one retained LiteDatabase, timed per insert); worker 1 is the peer P.
    var worker = int.Parse(args[6]);
    var peer = config["writer-".Length..];
    var done = Path.Combine(root, "done-0.json");
    if (worker == 0)
    {
        using (var warm = Open(Seed(Path.Combine(root, "warm-0.db"), null), 0, null))
            for (var i = 0; i < 10; i++) Work(warm, 0, i);
        using var db = Open(path, 0, null);
        Require(db.GetCollection("docs").FindById(1) != null, "writer first read");
        File.WriteAllText(Path.Combine(root, "ready-0"), "ready");
        Barrier();
        var each = new double[requests];
        var start = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < requests; i++)
        {
            var before = Stopwatch.GetTimestamp();
            Work(db, 0, i);
            each[i] = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
        }
        clock.Stop();
        Write(0, clock.Elapsed.TotalMilliseconds, start, DateTime.UtcNow, Distribution(each));
    }
    else
    {
        var count = 0;
        var idle = 0;
        var parked = 0;
        var peerLinger = peer.StartsWith("request-") ? LingerOf(peer["request-".Length..]) : 0;
        var start = DateTime.UtcNow;
        if (peer == "open-idle")
        {
            using var db = Open(path, 0, null);
            Require(db.GetCollection("docs").FindById(1) != null, "peer read");
            count = 1;
            File.WriteAllText(Path.Combine(root, "ready-1"), "ready");
            WaitFor(done);
        }
        else
        {
            Require(peer.StartsWith("request-linger"), "peer");
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(done))
            {
                if (deadline.Elapsed.TotalSeconds > 600) throw new TimeoutException("writer did not finish");
                using (var db = Open(path, peerLinger, null))
                    Require(db.GetCollection("docs").FindById(100 + count % 900) != null, "peer read");
                if (IdleAfterLoop()) idle++; // untimed: did this peer request leave an idle participant?
                if (ParkedAfterLoop()) parked++;
                if (count++ == 0) File.WriteAllText(Path.Combine(root, "ready-1"), "ready");
                Thread.Sleep(50);
            }
        }
        Write(1, 0, start, DateTime.UtcNow, new() { ["peerRequests"] = count, ["peerIdleAfterRequest"] = idle, ["peerParkedAfterRequest"] = parked, ["peer"] = peer });
    }
}
#if DEV
else if (mode == "probe")
{
    // The reuse validation's own file I/O (SharedIdleStamp.Probe.Read(EngineSettings, stage) on the S7 head: -log length,
    // .db identity, length, write and change time, first 16,384 bytes, -shm identity) plus Path.GetFullPath. No engine work.
    // A held connection keeps -shm present, as for an idle participant.
    Seed(path, password);
    using var holder = Open(path, 0, password);
    Require(holder.GetCollection("docs").FindById(1) != null, "holder read");
    var type = typeof(LiteDatabase).Assembly.GetType("LiteDB.Client.Shared.SharedIdleStamp+Probe", true)!;
    var read = type.GetMethod("Read", BindingFlags.Static | BindingFlags.NonPublic)!
        .CreateDelegate<Func<LiteDB.Engine.EngineSettings, string, object>>();
    object Once() => read(new LiteDB.Engine.EngineSettings { Filename = Path.GetFullPath(path), Password = password }, "validate");
    var sample = Once();
    Require((bool)type.GetField("LogEmpty", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sample)!, "probe -log empty");
    Require(((byte[])type.GetField("Header", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sample)!).Length == 16384, "probe header bytes");
    for (var i = 0; i < 100; i++) Once();
    var each = new double[requests];
    var start = DateTime.UtcNow;
    var clock = Stopwatch.StartNew();
    for (var i = 0; i < requests; i++)
    {
        var before = Stopwatch.GetTimestamp();
        Once();
        each[i] = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
    }
    clock.Stop();
    Write(0, clock.Elapsed.TotalMilliseconds, start, DateTime.UtcNow, Distribution(each));
}
#endif
else throw new ArgumentException("mode");

(double, DateTime, DateTime, bool) Measure(int slot, CountdownEvent ready)
{
    using (var warm = new Requests(Seed(Path.Combine(root, $"warm-{slot}.db"), null), baseConfig, linger, Work, Open))
        for (var i = 0; i < 10; i++) warm.Run(slot, i);
    var log = Path.Combine(root, "requests-log.db");
    seedLogBytes = File.Exists(log) ? new FileInfo(log).Length : 0;
    var main = new Requests(path, baseConfig, linger, Work, Open);
    main.Prime();
    Requests.ResetPhases();
    ready.Signal();
    Barrier();
    var turn = Path.Combine(root, "turn");
    var clock = new Stopwatch();
    var start = DateTime.UtcNow;
    if (!pair) clock.Start();
    for (var i = 0; i < requests; i++)
    {
        // Pair: the two processes alternate; only the request itself is timed.
        if (pair) WaitTurn(turn, 2 * i + slot);
        if (pair) clock.Start();
        var began = Stopwatch.GetTimestamp();
        main.Run(slot, i);
        var took = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
        if (pair) clock.Stop();
        lock (requestMs) requestMs.Add(took);
        if (!pair && threads == 1 && linger > 0)
        {
            // Untimed: the loop clock stops around the reflection check.
            clock.Stop();
            if (ParkedAfterLoop()) oneParked++;
            clock.Start();
        }
        if (pair && IdleAfterLoop()) pairIdle++;
        if (pair && ParkedAfterLoop()) pairParked++;
        if (pair) PassTurn(turn, 2 * i + slot + 1, slot);
    }
    clock.Stop();
    var end = DateTime.UtcNow;
    main.Dispose();
    if (ParkedAfterLoop()) parkedAfterLoop = true;
    return (clock.Elapsed.TotalMilliseconds, start, end, IdleAfterLoop());
}

// Untimed evidence that the configuration did what it names: after the last request's Dispose, is this
// process's participant for the measured file retained idle (linger) or gone (linger 0)?
bool IdleAfterLoop() => Participant() is { } table &&
    (bool)table.GetType().GetProperty("Idle", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(table)!;

// Untimed: does the idle participant hold a parked connection that the next open can adopt (design 6.2)?
bool ParkedAfterLoop() => Participant() is { } table &&
    table.GetType().GetField("_parked", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(table) != null;

object? Participant()
{
#if DEV
    var registry = typeof(LiteDatabase).Assembly.GetType("LiteDB.Client.Shared.SharedParticipantRegistry", true)!;
    var entries = (System.Collections.IDictionary)registry.GetField("Entries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
    foreach (System.Collections.DictionaryEntry entry in entries)
    {
        var key = (string)entry.Key;
        if (!key.EndsWith("requests.db") || !key.Contains(Path.GetFileName(root))) continue;
        var table = entry.Value!.GetType().GetField("Table", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(entry.Value);
        if (table != null) return table;
    }
#endif
    return null;
}

Dictionary<string, object> PerRequest()
{
    double[] each;
    lock (requestMs) each = requestMs.ToArray();
    if (each.Length == 0) return new();
    var rest = each.Skip(1).OrderBy(v => v).ToArray();
    var sorted = each.OrderBy(v => v).ToArray();
    double At(double[] values, double q) => values.Length == 0 ? 0 : values[Math.Min(values.Length - 1, (int)(q * values.Length))];
    return new()
    {
        ["count"] = each.Length, ["firstMs"] = each[0], ["secondMs"] = each.Length > 1 ? each[1] : 0,
        ["medianMs"] = At(sorted, .5), ["p90Ms"] = At(sorted, .9), ["maxMs"] = sorted[^1],
        ["meanMs"] = each.Average(), ["meanAfterFirstMs"] = rest.Length == 0 ? 0 : rest.Average(),
        ["medianAfterFirstMs"] = At(rest, .5)
    };
}

static int LingerOf(string config) =>
    config.StartsWith("linger") ? int.Parse(config["linger".Length..], System.Globalization.CultureInfo.InvariantCulture) : 0;

void Barrier()
{
    WaitFor(Path.Combine(root, "go"), 120);
    var release = DateTime.Parse(File.ReadAllText(Path.Combine(root, "go")), null,
        System.Globalization.DateTimeStyles.RoundtripKind);
    while (DateTime.UtcNow < release) Thread.SpinWait(100);
}

bool Work(LiteDatabase db, int slot, int iteration)
{
    var col = db.GetCollection("docs");
    if (scenario == "read")
    {
        var id = 100 + (iteration + slot) % 900;
        Require(col.FindById(id)?["value"].AsInt32 == 0, "point read");
        return false;
    }
    if (scenario == "insert")
    {
        var id = 1001 + slot * requests + iteration;
        Require(col.Insert(new BsonDocument { ["_id"] = id, ["value"] = id }).AsInt32 == id, "insert");
        return true;
    }
    if (scenario == "mixed")
    {
        for (var id = 1; id <= 10; id++)
            Require(col.FindById(id)?["payload"].AsString == new string('x', 96), "mixed read");
        // Each slot owns one update row; no application-level read/modify/write race.
        Require(col.Update(new BsonDocument
        {
            ["_id"] = slot + 1, ["value"] = iteration + 1, ["payload"] = new string('x', 96)
        }), "update");
        return true;
    }
    throw new ArgumentException("scenario");
}

void Write(int worker, double milliseconds, DateTime start, DateTime end, Dictionary<string, object> extra)
{
    var assembly = typeof(LiteDatabase).Assembly;
    var row = new Dictionary<string, object?>
    {
        ["worker"] = worker, ["requests"] = requests, ["scenario"] = scenario, ["workers"] = slots, ["config"] = config,
        ["milliseconds"] = milliseconds, ["start"] = start, ["end"] = end, ["smoke"] = smoke,
        ["runtime"] = RuntimeInformation.FrameworkDescription, ["framework"] = AppContext.TargetFrameworkName,
        ["os"] = RuntimeInformation.OSDescription, ["architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
        ["processorCount"] = Environment.ProcessorCount,
        ["assemblyVersion"] = assembly.GetName().Version!.ToString(),
        ["assemblySha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location))),
        ["candidateCommit"] = Environment.GetEnvironmentVariable("BENCHMARK_CANDIDATE_SHA"),
        ["harnessCommit"] = Environment.GetEnvironmentVariable("BENCHMARK_HARNESS_SHA"),
        ["jobRound"] = Environment.GetEnvironmentVariable("BENCHMARK_ROUND"),
        ["tieredCompilation"] = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
        ["tempPath"] = Path.GetTempPath()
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
    return new() { ["meanMs"] = each.Average(), ["medianMs"] = At(.5), ["p90Ms"] = At(.9), ["p99Ms"] = At(.99), ["maxMs"] = sorted[^1] };
}

static void WaitFor(string file, int seconds = 600)
{
    var clock = Stopwatch.StartNew();
    while (!File.Exists(file))
    {
        if (clock.Elapsed.TotalSeconds > seconds) throw new TimeoutException("waiting for " + Path.GetFileName(file));
        Thread.Sleep(1);
    }
}

static void WaitTurn(string file, int turn)
{
    var clock = Stopwatch.StartNew();
    while (true)
    {
        try { if (int.Parse(File.ReadAllText(file)) == turn) return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { }
        if (clock.Elapsed.TotalSeconds > 600) throw new TimeoutException("pair turn " + turn);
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

static LiteDatabase Open(string filename, int linger, string? password)
{
    var connection = new ConnectionString { Filename = filename, Connection = ConnectionType.Shared,
        Collation = new Collation(127, System.Globalization.CompareOptions.Ordinal), Password = password };
#if DEV
    Require(connection.SharedOneFile && connection.DurableCommits, "v6 defaults required");
    // The candidate's default (0 on the S7 head); a re-run on a head with another default states it.
    Require(connection.SharedLinger == int.Parse(Environment.GetEnvironmentVariable("BENCHMARK_DEFAULT_LINGER") ?? "0"),
        "candidate default linger");
    connection.SharedLinger = linger;
    // perf-3145: "nd-" cells (run.py) compare v6 with DurableCommits=false against 5.0.21, apples to apples.
    if (Environment.GetEnvironmentVariable("BENCHMARK_NONDURABLE") == "1") connection.DurableCommits = false;
#else
    Require(Environment.GetEnvironmentVariable("BENCHMARK_NONDURABLE") != "1", "5.0.21 has no durable setting");
    Require(linger == 0, "5.0.21 has no linger");
#endif
    return new LiteDatabase(connection);
}

static string Seed(string filename, string? password)
{
    using var db = Open(filename, 0, password);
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
