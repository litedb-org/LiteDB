using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace AllocAnalyzer;

/// <summary>
/// Attributes the allocations of each traced scenario to types, call sites and phases.
/// Usage: AllocAnalyzer &lt;trace dir containing traces.json&gt; &lt;output.json&gt;
/// Bytes come from AllocationTick events (one per ~100 KB, with the stack and type of the allocation that
/// crossed the threshold): unbiased, standard error about 1/sqrt(ticks). Object counts divide a type's tick
/// bytes by its average object size, which GCSampledObjectAllocationHigh buckets give exactly. The buckets
/// are not used for shares: their last, unclosed part is lost and their stack is the one that closed them.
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
            var files = item.GetProperty("files").EnumerateArray().Select(f => Path.Combine(dir, f.GetString()!)).ToArray();
            var ops = item.GetProperty("ops").GetInt32();
            Console.WriteLine($"analyzing {files[0]}");
            var analysis = new Analysis();
            foreach (var file in files) Analyze(file, analysis);
            results.Add(new
            {
                api = item.GetProperty("api").GetString(),
                entity = item.GetProperty("entity").GetString(),
                scenario = item.GetProperty("scenario").GetString(),
                ops,
                docsPerOp = item.GetProperty("docsPerOp").GetInt32(),
                analysis.EventsLost,
                ticks = analysis.Tick.Count,
                tickBytesPerOp = analysis.Tick.Bytes / ops,
                objectsPerOp = analysis.Types.Sum(t => analysis.Objects(t.Key, t.Value.Bytes)) / ops,
                byPhase = Top(analysis, analysis.Phases, ops, 20),
                byType = Top(analysis, analysis.Types, ops, 40),
                bySite = Top(analysis, analysis.Sites, ops, 60),
                byMethod = Top(analysis, analysis.Methods, ops, 80)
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

    private static object[] Top(Analysis analysis, Dictionary<string, Weight> weights, int ops, int count) => weights
        .OrderByDescending(x => x.Value.Bytes)
        .Take(count)
        .Select(x => (object)new
        {
            key = x.Key,
            bytesPerOp = x.Value.Bytes / ops,
            objectsPerOp = x.Value.ByType.Sum(t => analysis.Objects(t.Key, t.Value)) / ops,
            share = x.Value.Bytes / analysis.Tick.Bytes
        })
        .ToArray();

    private sealed class Weight
    {
        public double Bytes;
        public double Count;
        public readonly Dictionary<string, double> ByType = new();

        public void Add(string type, double bytes, double count)
        {
            Bytes += bytes;
            Count += count;
            ByType[type] = ByType.GetValueOrDefault(type) + bytes;
        }
    }

    private sealed class Analysis
    {
        public readonly Weight Tick = new();
        public readonly Dictionary<string, Weight> Phases = new();
        public readonly Dictionary<string, Weight> Types = new();
        public readonly Dictionary<string, Weight> Sites = new();
        public readonly Dictionary<string, Weight> Methods = new();
        public readonly Dictionary<string, Weight> Buckets = new();
        public int EventsLost;

        /// <summary>Type names differ between the two events ("X[]" and "X[][]" agree, generics do not), so match loosely.</summary>
        public double Objects(string type, double bytes)
        {
            if (_sizes == null)
            {
                _sizes = new Dictionary<string, Weight>();
                foreach (var (name, weight) in Buckets) Slot(_sizes, Loose(name)).Add("", weight.Bytes, weight.Count);
            }
            return _sizes.TryGetValue(Loose(type), out var known) && known.Bytes > 0 ? bytes * known.Count / known.Bytes : bytes / 64;
        }

        private Dictionary<string, Weight>? _sizes;

        private static string Loose(string name)
        {
            var array = name.EndsWith("[]", StringComparison.Ordinal);
            var cut = name.IndexOfAny(new[] { '`', '[' });
            var plain = cut > 0 ? name[..cut] : name;
            return plain[(plain.LastIndexOfAny(new[] { '.', '+' }) + 1)..] + (array ? "[]" : "");
        }
    }

    private static Weight Slot(Dictionary<string, Weight> map, string key)
    {
        if (!map.TryGetValue(key, out var weight)) map[key] = weight = new Weight();
        return weight;
    }

    private static void Analyze(string nettrace, Analysis analysis)
    {
        var etlx = TraceLog.CreateFromEventPipeDataFile(nettrace);
        using var log = new TraceLog(etlx);
        analysis.EventsLost += log.EventsLost;
        var source = log.Events.GetSource();
        source.Clr.TypeBulkType += TypeNames.Add;
        source.Clr.GCSampledObjectAllocation += data =>
        {
            Slot(analysis.Buckets, TypeNames.Name(data.TypeID)).Add("", data.TotalSizeForTypeSample, data.ObjectCountForTypeSample);
        };
        source.Clr.GCAllocationTick += data =>
        {
            var frames = Frames(data.CallStack());
            if (IsTraceConsumer(frames)) return;
            var type = data.TypeName;
            analysis.Tick.Add(type, data.AllocationAmount64, 1);
            Slot(analysis.Types, type).Add(type, data.AllocationAmount64, 1);
            Slot(analysis.Phases, AllocAnalyzer.Phases.Classify(frames)).Add(type, data.AllocationAmount64, 1);
            Slot(analysis.Sites, AllocAnalyzer.Phases.Site(frames) + " :: " + type).Add(type, data.AllocationAmount64, 1);
            foreach (var method in AllocAnalyzer.Phases.Methods(frames)) Slot(analysis.Methods, method).Add(type, data.AllocationAmount64, 1);
        };
        source.Process();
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
