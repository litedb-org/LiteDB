using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiteDB;

namespace AllocationReport;

/// <summary>
/// Allocation report: bytes per operation for the BsonDocument, runtime-mapped and generated APIs.
/// Usage: AllocV6 --library v6 --out result.json [--runs 3] [--trace dir] [--filter regex]
///        AllocV6 --smoke  (tiny functional check of every scenario; prints no measurements)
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
            using (var db = new LiteDatabase(Connection(Path.Combine(root, "alloc.db")), mapper))
            {
                foreach (var scenario in Catalog.Build(db, sizes).Where(s => filter == null || filter.IsMatch(s.Key)))
                {
                    Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {scenario.Key}");
                    scenario.Prepare(0);
                    scenario.Execute();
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
                        var file = $"{scenario.Api}-{scenario.Entity}-{scenario.Name}.nettrace";
                        scenario.Prepare(runs + 1);
                        using (AllocationTrace.Start(Path.Combine(traceDir, file))) scenario.Execute();
                        traces.Add(new TraceEntry(scenario.Api, scenario.Entity, scenario.Name, scenario.Ops, scenario.DocsPerOp, file));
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

    private static ConnectionString Connection(string path)
    {
        var connection = new ConnectionString
        {
            Filename = path, Connection = ConnectionType.Direct,
            Collation = new Collation(127, System.Globalization.CompareOptions.Ordinal)
        };
#if DEV
        // docs/v6-decisions.md D-12: compare v6 non-durable with 5.0.21.
        connection.DurableCommits = false;
#endif
        return connection;
    }
}
