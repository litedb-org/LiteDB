using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using LiteDB;
using LiteDB.Vector;

// Report-only production measurements. Deliberately refuse local execution.
if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
    throw new InvalidOperationException("Run this workload in GitHub Actions only.");
var count = args.Length > 0 ? int.Parse(args[0]) : 10000;
var operations = args.Length > 1 ? int.Parse(args[1]) : 100;
var output = Path.GetFullPath(args.Length > 2 ? args[2] : "vector-mutations.json");
var dimensions = args.Length > 3 ? int.Parse(args[3]) : 64;
var rounds = args.Length > 4 ? int.Parse(args[4]) : 5;
var metric = args.Length > 5 ? Enum.Parse<VectorDistanceMetric>(args[5], ignoreCase: true) : VectorDistanceMetric.Euclidean;
if (count < 100 || operations < 1 || rounds < 1 || operations * rounds > count / 2) throw new ArgumentOutOfRangeException(nameof(count));
var root = Path.Combine(Path.GetTempPath(), "litedb-vector-mutations-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
// A delete that cannot re-link a neighbour it hid reports through a trace warning.
var hidden = new HiddenVectorReports();
Trace.Listeners.Add(hidden);
try
{
    Run(100, 10, 1, dimensions, metric, Path.Combine(root, "warmup", "vectors.db"));
    var samples = Run(count, operations, rounds, dimensions, metric, Path.Combine(root, "measured", "vectors.db"));
    Thread.Sleep(500); // Trace warnings are delivered from the thread pool.
    var assembly = typeof(LiteDatabase).Assembly;
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    File.WriteAllText(output, System.Text.Json.JsonSerializer.Serialize(new
    {
        count, operations, rounds, dimensions, metric = metric.ToString(), seed = 3142,
        reportOnly = true,
        runtime = RuntimeInformation.FrameworkDescription,
        os = RuntimeInformation.OSDescription,
        framework = AppContext.TargetFrameworkName,
        sourceCommit = Environment.GetEnvironmentVariable("BENCHMARK_SOURCE_SHA"),
        candidateCommit = Environment.GetEnvironmentVariable("BENCHMARK_CANDIDATE_SHA"),
        assembly = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        assemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location))),
        hiddenVectorReports = hidden.Count,
        samples
    }, new JsonSerializerOptions { WriteIndented = true }));
}
finally { Directory.Delete(root, true); }

// One build, then `rounds` insert/update/delete phases over disjoint ids, so every
// scenario has several samples from the same process and graph.
static object Run(int count, int operations, int rounds, int dimensions, VectorDistanceMetric metric, string filename)
{
    Directory.CreateDirectory(Path.GetDirectoryName(filename)!);
    using var db = new LiteDatabase(filename);
    db.CheckpointSize = 0;
    var docs = db.GetCollection<VectorDocument>("vectors");
    docs.Insert(Enumerable.Range(1, count).Select(id => Create(id, dimensions)));
    var samples = new List<object>();
    Measure("vector-build", 0, 1, () => docs.EnsureIndex("embedding_idx", "$.Embedding",
        new VectorIndexOptions((ushort)dimensions, metric)));
    db.Checkpoint();
    for (var round = 0; round < rounds; round++)
    {
        var first = round * operations;
        Measure("vector-insert", round, operations, () =>
        {
            for (var i = 1; i <= operations; i++) docs.Insert(Create(count + first + i, dimensions));
        });
        Measure("vector-update", round, operations, () =>
        {
            for (var i = 1; i <= operations; i++)
            {
                var document = Create(first + i, dimensions);
                document.Embedding = Create(-(first + i), dimensions).Embedding;
                if (!docs.Update(document)) throw new InvalidOperationException("Update lost a document.");
            }
        });
        Measure("vector-delete", round, operations, () =>
        {
            for (var i = 1; i <= operations; i++)
                if (!docs.Delete(first + i)) throw new InvalidOperationException("Delete lost a document.");
        });
    }
    var mutated = operations * rounds;
    var expected = Enumerable.Range(mutated + 1, count).ToArray();
    if (!docs.FindAll().Select(x => x.Id).OrderBy(x => x).SequenceEqual(expected))
        throw new InvalidOperationException("Mutation identity oracle failed.");
    var target = Create(0, dimensions).Embedding;
    var exact = docs.Query().WhereNear(x => x.Embedding, target, double.MaxValue).ToArray();
    if (exact.Length != count) throw new InvalidOperationException("Exact scan omitted surviving documents.");
    var ann = docs.Query().TopKNear(x => x.Embedding, target, 10).ToArray();
    if (ann.Length != 10 || ann.Any(x => x.Id <= mutated))
        throw new InvalidOperationException("ANN returned stale/missing documents.");
    return new { samples, deferred = IsDeferred(), exactCount = exact.Length };

    // Deferred repair switches public queries to exact scans without an error.
    bool IsDeferred() => db.Execute(
        "SELECT vectorRepairDeferred FROM $indexes WHERE collection = 'vectors' AND name = 'embedding_idx'")
        .ToArray().Any(row => row["vectorRepairDeferred"].IsBoolean && row["vectorRepairDeferred"].AsBoolean);

    void Measure(string scenario, int round, int items, Action action)
    {
        var allocated = GC.GetTotalAllocatedBytes();
        var watch = Stopwatch.StartNew();
        action();
        watch.Stop();
        samples.Add(new
        {
            scenario, round, operations = items, milliseconds = watch.Elapsed.TotalMilliseconds,
            allocatedBytes = GC.GetTotalAllocatedBytes() - allocated,
            deferredRepair = IsDeferred(),
            dataBytes = new FileInfo(filename).Length,
            directoryBytes = Directory.GetFiles(Path.GetDirectoryName(filename)!).Sum(path => new FileInfo(path).Length)
        });
    }
}

static VectorDocument Create(int id, int dimensions)
{
    var random = new Random(unchecked(3142 + id * 7919));
    return new VectorDocument { Id = id, Embedding = Enumerable.Range(0, dimensions).Select(_ => (float)random.NextDouble()).ToArray() };
}

public sealed class HiddenVectorReports : TraceListener
{
    private int _count;
    public int Count => Volatile.Read(ref _count);
    public override void Write(string? message) { }
    public override void WriteLine(string? message) { }
    public override void TraceEvent(TraceEventCache? cache, string source, TraceEventType type, int id, string? message)
    {
        if (message != null && message.Contains("could not re-link")) Interlocked.Increment(ref _count);
    }
}

public sealed class VectorDocument
{
    public int Id { get; set; }
    public float[] Embedding { get; set; } = Array.Empty<float>();
}
