using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiteDB;

namespace SpeedReport;

/// <summary>
/// Speed report: one process measures one library, document set and API.
/// Usage: SpeedV6 --set small|medium|heavy|lookup|commit|fields --api doc|mapped|generated|one_sync|one_sync_lazy --out result.json [--filter regex]
///        SpeedV6 --workload find_with_log --callers 256 --style threads|pool [--durable] --out result.json
///        SpeedV6 --disk --out result.json  (flush time of the temporary directory's disk)
///        SpeedV6 --smoke  (tiny functional check of every scenario; prints no measurements)
/// Measurements run on GitHub Actions only.
/// </summary>
internal static class Program
{
    private const int Windows = 3;

    private static int Main(string[] args)
    {
        try
        {
            if (args.Contains("--smoke"))
            {
                foreach (var api in Apis)
                    foreach (var set in new[] { "small", "medium", "heavy" }) Run(set, api, smoke: true, filter: null);
                foreach (var set in new[] { "lookup", "commit" }) Run(set, "mapped", smoke: true, filter: null);
                Run("fields", "doc", smoke: true, filter: null);
#if DEV
                foreach (var api in new[] { "one_sync", "one_sync_lazy" }) Run("commit", api, smoke: true, filter: null);
#endif
                foreach (var name in Throughput.Workloads)
                    foreach (var style in new[] { "threads", "pool" })
                        foreach (var durable in Durability)
                            InDirectory(root => RunThroughput(root, name, callers: name.EndsWith("_own_database", StringComparison.Ordinal) ? 3 : 20, style, durable, TimeSpan.FromMilliseconds(200), requireSuccess: true));
                Console.WriteLine("SMOKE OK: every scenario ran and passed its workload checks.");
                return 0;
            }
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            {
                Console.Error.WriteLine("Measurements are restricted to GitHub Actions; do not run locally (use --smoke for a functional check).");
                return 1;
            }

            string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i ? args[i + 1] : null;
            var filter = Option("--filter");
            var result = args.Contains("--disk") ? InDirectory(Throughput.DiskFlush) :
                Option("--workload") is { } workload ? InDirectory(root => RunThroughput(root, workload, int.Parse(Option("--callers")!),
                    Option("--style")!, durable: args.Contains("--durable"), TimeSpan.FromSeconds(5), requireSuccess: false)) :
                Run(Option("--set")!, Option("--api")!, smoke: false, string.IsNullOrEmpty(filter) ? null : new Regex(filter));
            var output = Path.GetFullPath(Option("--out")!);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output, System.Text.Json.JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static object InDirectory(Func<string, object> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "litedb-speed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            return action(root);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static object RunThroughput(string root, string workload, int callers, string style, bool durable, TimeSpan duration, bool requireSuccess)
    {
        var result = Throughput.Run(number => new LiteDatabase(Connection(Path.Combine(root, $"throughput{number}.db"), durable)),
            workload, callers, pool: style == "pool", duration, requireSuccess);
        return new { workload, callers, style, durable, identity = Identity(), result };
    }

    private static object Run(string set, string api, bool smoke, Regex? filter) => InDirectory(root =>
    {
        var mapper = new BsonMapper();
#if DEV
        LiteDB.Generated.LiteDbGeneratedMappings.Register(mapper);
#endif
        var path = Path.Combine(root, "speed.db");
        var results = new List<ScenarioResult>();
        using (var db = new LiteDatabase(Connection(path, durable: false, oneSync: api.StartsWith("one_sync", StringComparison.Ordinal)), mapper))
        {
#if DEV
            if (api == "one_sync_lazy") EarlyWriteback.Disable(db);
#endif
            var scenarios = Catalog.Build(db, set, api, Sizes.For(set, smoke));
            // The file after seeding and its checkpoint: shows which storage format the documents got.
            var seedBytes = new FileInfo(path).Length;
            foreach (var scenario in scenarios)
            {
                // Later writes need the documents of earlier ones, so a filter only drops the measurement.
                var windows = new List<WindowSample>();
                for (var slot = 0; slot <= Windows; slot++)
                {
                    scenario.Prepare(slot);
                    var logBefore = Throughput.LogLength(db);
                    var sample = Window.Measure(() => scenario.Execute(slot));
                    sample = sample with { logBytes = Throughput.LogLength(db) - logBefore };
                    scenario.Verify(slot);
                    if (slot > 0) windows.Add(sample);
                }
                if (filter == null || filter.IsMatch(scenario.Name))
                    results.Add(new ScenarioResult(scenario.Name, scenario.Ops, scenario.DocsPerOp, windows));
                if (!smoke) Console.WriteLine($"{scenario.Name}: {string.Join(" / ", windows.Select(w => w.milliseconds.ToString("F1")))} ms");
            }
#if DEV
            Check.That(EarlyWriteback.IsDisabled(db) == (api == "one_sync_lazy"), "early writeback");
#endif
            return new { set, api, seedBytes, identity = Identity(), scenarios = results };
        }
    });

    private static object Identity()
    {
        var assembly = typeof(LiteDatabase).Assembly;
        return new
        {
            framework = AppContext.TargetFrameworkName,
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            cpuCount = Environment.ProcessorCount,
            tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "default",
            assembly = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            assemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location)))
        };
    }

#if DEV
    private static readonly string[] Apis = { "doc", "mapped", "generated" };
    private static readonly bool[] Durability = { false, true };
#else
    private static readonly string[] Apis = { "doc", "mapped" };
    // 5.0.21 has no durable commits.
    private static readonly bool[] Durability = { false };
#endif

    private static ConnectionString Connection(string path, bool durable, bool oneSync = false)
    {
        var connection = new ConnectionString
        {
            Filename = path, Connection = ConnectionType.Direct,
            Collation = new Collation(127, System.Globalization.CompareOptions.Ordinal)
        };
#if DEV
        // docs/v6-decisions.md D-12: compare v6 non-durable with 5.0.21.
        connection.DurableCommits = durable;
        if (oneSync)
        {
            // Diagnosis only: this mode can lose data after a power failure (docs/checkpoint-modes.md).
            connection.CheckpointSyncs = 1;
            connection.CheckpointSyncsExperimental = true;
        }
#else
        Check.That(!durable && !oneSync, "5.0.21 has no durable commits and no checkpoint modes");
#endif
        return connection;
    }
}
