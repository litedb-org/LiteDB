using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiteDB;

namespace AllocationReport;

/// <summary>
/// Allocation report: bytes per operation for the BsonDocument, runtime-mapped and generated APIs.
/// Usage: AllocV6 --library v6 --api doc|mapped|generated --out result.json [--runs 3] [--trace dir]
///        [--filter regex] [--storage Auto|Legacy]
///        AllocV6 --api generated --smoke  (tiny functional check of every scenario; prints no measurements)
/// Measurements run on GitHub Actions only.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var options = args.Select((value, index) => (value, index))
            .Where(x => x.value.StartsWith("--", StringComparison.Ordinal))
            .ToDictionary(x => x.value[2..], x => x.index + 1 < args.Length && !args[x.index + 1].StartsWith("--", StringComparison.Ordinal) ? args[x.index + 1] : "true");
        var smoke = options.ContainsKey("smoke");
        if (!smoke && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            Console.Error.WriteLine("Measurements are restricted to GitHub Actions; do not run locally (use --smoke for a functional check).");
            return 1;
        }

        var api = options.GetValueOrDefault("api", "doc");
        var runs = smoke ? 1 : int.Parse(options.GetValueOrDefault("runs", "3"));
        var sizes = smoke ? new Sizes(300, 20, 20) : new Sizes(10_000, 1_000, 2_000);
        var filter = options.TryGetValue("filter", out var pattern) ? new Regex(pattern) : null;
        var traceDir = options.GetValueOrDefault("trace");
        var root = Path.Combine(Path.GetTempPath(), "litedb-alloc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var mapper = new BsonMapper();
#if DEV
            LiteDB.Generated.LiteDbGeneratedMappings.Register(mapper);
#endif
            var results = new List<ScenarioResult>();
            var traces = new List<TraceEntry>();
            using (var db = new LiteDatabase(Connection(Path.Combine(root, "alloc.db"), options), mapper))
            {
                foreach (var scenario in Catalog.Build(db, sizes, api).Where(s => filter == null || filter.IsMatch(s.Key)))
                {
                    Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {scenario.Key}");
                    scenario.Prepare(0);
                    var warmup = GC.GetAllocatedBytesForCurrentThread();
                    scenario.Execute();
                    warmup = GC.GetAllocatedBytesForCurrentThread() - warmup;
                    var samples = new List<RunSample>();
                    for (var slot = 1; slot <= runs; slot++)
                    {
                        scenario.Prepare(slot);
                        samples.Add(Window.Measure(scenario.Execute));
                    }
                    if (samples.Count > 0)
                    {
                        results.Add(new ScenarioResult(scenario.Api, scenario.Entity, scenario.Name, scenario.Ops, scenario.DocsPerOp,
                            samples, Median(samples.Select(s => (double)s.threadBytes)) / scenario.Ops,
                            Median(samples.Select(s => (double)s.processBytes)) / scenario.Ops));
                    }
                    if (traceDir != null)
                    {
                        Directory.CreateDirectory(traceDir);
                        traces.Add(Trace(scenario, traceDir, runs + 1, warmup));
                    }
                }
            }

            var json = new JsonSerializerOptions { WriteIndented = true };
            if (traceDir != null) File.WriteAllText(Path.Combine(traceDir, "traces.json"), System.Text.Json.JsonSerializer.Serialize(Identity(options, traces), json));
            if (smoke)
            {
                Console.WriteLine("SMOKE OK: every scenario ran and passed its workload checks.");
                return 0;
            }

            if (options.TryGetValue("out", out var output))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
                File.WriteAllText(output, System.Text.Json.JsonSerializer.Serialize(Identity(options, results), json));
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// Traces about 200 MB of allocations (2000 allocation ticks), at most 40 executions of a read. Write
    /// scenarios consume a slot per execution, so they always trace the same four slots in four sessions.
    /// </summary>
    private static TraceEntry Trace(Scenario scenario, string directory, int firstSlot, long bytesPerExecution)
    {
        var executions = scenario.Writes ? 4 : (int)Math.Clamp(200_000_000 / Math.Max(1, bytesPerExecution) + 1, 1, 40);
        var sessions = scenario.Writes ? executions : 1;
        var files = new List<string>();
        for (var session = 0; session < sessions; session++)
        {
            var file = $"{scenario.Api}-{scenario.Entity}-{scenario.Name}-{session}.nettrace";
            scenario.Prepare(firstSlot + session);
            using (AllocationTrace.Start(Path.Combine(directory, file)))
            {
                for (var i = 0; i < executions / sessions; i++) scenario.Execute();
            }
            files.Add(file);
        }
        return new TraceEntry(scenario.Api, scenario.Entity, scenario.Name, scenario.Ops * executions, scenario.DocsPerOp, files);
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(x => x).ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static object Identity<T>(Dictionary<string, string> options, List<T> items)
    {
        var assembly = typeof(LiteDatabase).Assembly;
        return new
        {
            library = options.GetValueOrDefault("library", "unknown"),
            storage = IsDev ? options.GetValueOrDefault("storage", "Auto") : "BSON",
            framework = AppContext.TargetFrameworkName,
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "default",
            assembly = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            assemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location))),
            libraryCommit = Environment.GetEnvironmentVariable("ALLOC_LIBRARY_SHA"),
            harnessCommit = Environment.GetEnvironmentVariable("ALLOC_HARNESS_SHA"),
            durableCommits = IsDev ? "false" : "n/a (5.0.21)",
            items
        };
    }

#if DEV
    private const bool IsDev = true;
#else
    private const bool IsDev = false;
#endif

    private static ConnectionString Connection(string path, Dictionary<string, string> options)
    {
        var connection = new ConnectionString
        {
            Filename = path, Connection = ConnectionType.Direct,
            Collation = new Collation(127, System.Globalization.CompareOptions.Ordinal)
        };
#if DEV
        // docs/v6-decisions.md D-12: compare v6 non-durable with 5.0.21.
        connection.DurableCommits = false;
        connection.CompactStorage = Enum.Parse<CompactStorageMode>(options.GetValueOrDefault("storage", "Auto"));
#endif
        return connection;
    }
}
