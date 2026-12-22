using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace AllocAnalyzer;

/// <summary>
/// Attributes the allocations of each traced scenario to types, call sites and phases.
/// Usage: AllocAnalyzer &lt;trace dir containing traces.json&gt; &lt;output.json&gt;
/// Two independent weights are reported. "sampled" sums GCSampledObjectAllocationHigh buckets (bytes and
/// object counts per type; the stack is the one of the allocation that closed the bucket, so a type
/// allocated at several sites is attributed to the busier one). "tick" sums AllocationTick events
/// (~100 KB each, stack of the allocation that crossed the threshold): unbiased but coarse.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var dir = args[0];
        using var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "traces.json")));
        var startup = Path.Combine(dir, "process.nettrace");
        if (File.Exists(startup)) TypeNames.Collect(startup);
        var results = new List<object>();
        foreach (var item in index.RootElement.GetProperty("items").EnumerateArray())
        {
            var file = Path.Combine(dir, item.GetProperty("file").GetString()!);
            var ops = item.GetProperty("ops").GetInt32();
            Console.WriteLine($"analyzing {file}");
            var analysis = Analyze(file);
            results.Add(new
            {
                api = item.GetProperty("api").GetString(),
                entity = item.GetProperty("entity").GetString(),
                scenario = item.GetProperty("scenario").GetString(),
                ops,
                docsPerOp = item.GetProperty("docsPerOp").GetInt32(),
                analysis.EventsLost,
                sampledBytesPerOp = analysis.Sampled.Bytes / ops,
                sampledObjectsPerOp = analysis.Sampled.Count / ops,
                tickBytesPerOp = analysis.Tick.Bytes / ops,
                byCategory = Top(analysis.Categories, ops, 20),
                byType = Top(analysis.Types, ops, 25),
                bySite = Top(analysis.Sites, ops, 30),
                byTickSite = Top(analysis.TickSites, ops, 15)
            });
        }
        var output = new
        {
            source = index.RootElement.Clone(),
            results
        };
        File.WriteAllText(args[1], JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static object[] Top(Dictionary<string, Weight> weights, int ops, int count) => weights
        .OrderByDescending(x => x.Value.Bytes)
        .Take(count)
        .Select(x => (object)new { key = x.Key, bytesPerOp = x.Value.Bytes / ops, objectsPerOp = x.Value.Count / ops })
        .ToArray();

    private sealed class Weight
    {
        public double Bytes;
        public double Count;

        public void Add(double bytes, double count)
        {
            Bytes += bytes;
            Count += count;
        }
    }

    private sealed class Analysis
    {
        public readonly Weight Sampled = new();
        public readonly Weight Tick = new();
        public readonly Dictionary<string, Weight> Categories = new();
        public readonly Dictionary<string, Weight> Types = new();
        public readonly Dictionary<string, Weight> Sites = new();
        public readonly Dictionary<string, Weight> TickSites = new();
        public int EventsLost;
    }

    private static Weight Slot(Dictionary<string, Weight> map, string key)
    {
        if (!map.TryGetValue(key, out var weight)) map[key] = weight = new Weight();
        return weight;
    }

    private static Analysis Analyze(string nettrace)
    {
        var etlx = TraceLog.CreateFromEventPipeDataFile(nettrace);
        using var log = new TraceLog(etlx);
        var analysis = new Analysis { EventsLost = log.EventsLost };
        var source = log.Events.GetSource();
        source.Clr.TypeBulkType += TypeNames.Add;
        source.Clr.GCSampledObjectAllocation += data =>
        {
            var type = TypeNames.Name(data.TypeID);
            var frames = Frames(data.CallStack());
            if (IsTraceConsumer(frames)) return;
            var bytes = (double)data.TotalSizeForTypeSample;
            var count = (double)data.ObjectCountForTypeSample;
            analysis.Sampled.Add(bytes, count);
            Slot(analysis.Types, type).Add(bytes, count);
            Slot(analysis.Categories, Phases.Classify(frames)).Add(bytes, count);
            Slot(analysis.Sites, Phases.Site(frames) + " :: " + type).Add(bytes, count);
        };
        source.Clr.GCAllocationTick += data =>
        {
            var frames = Frames(data.CallStack());
            if (IsTraceConsumer(frames)) return;
            analysis.Tick.Add(data.AllocationAmount64, 1);
            Slot(analysis.TickSites, Phases.Site(frames) + " :: " + data.TypeName).Add(data.AllocationAmount64, 1);
        };
        source.Process();
        return analysis;
    }

    /// <summary>The harness thread that copies the EventPipe stream to disk is not part of the workload.</summary>
    private static bool IsTraceConsumer(List<string> frames) => frames.Any(f =>
        f.StartsWith("AllocationReport.AllocationTrace", StringComparison.Ordinal) ||
        f.StartsWith("Microsoft.Diagnostics.NETCore.Client", StringComparison.Ordinal));

    private static List<string> Frames(TraceCallStack? stack)
    {
        var frames = new List<string>();
        for (var frame = stack; frame != null && frames.Count < 64; frame = frame.Caller)
        {
            var name = frame.CodeAddress.FullMethodName;
            if (string.IsNullOrEmpty(name)) continue;
            var paren = name.IndexOf('(');
            frames.Add(paren > 0 ? name[..paren] : name);
        }
        return frames;
    }
}
