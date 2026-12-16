using System.Diagnostics.Tracing;

namespace Ab5021Benchmarks;

// Diagnostic-only scenario boundaries (perf-3145 scratch). Inactive unless LITEDB_PROFILE=1.
[EventSource(Name = "LiteDB-ScenarioProfile")]
internal sealed class ProfileMarkers : EventSource
{
    internal static readonly ProfileMarkers Log = new();
    [Event(1)] public void Begin(string scenario) { if (IsEnabled()) WriteEvent(1, scenario); }
    [Event(2)] public void End(string scenario) { if (IsEnabled()) WriteEvent(2, scenario); }
    internal static bool Enabled => Environment.GetEnvironmentVariable("LITEDB_PROFILE") == "1";

    internal static void Mark(string kind, string scenario)
    {
        if (!Enabled) return;
        if (kind == "begin") Log.Begin(scenario);
        // strace marker: an openat of a path that never exists.
        try { using var _ = File.OpenRead($"/tmp/litedb-marker-{kind}-{scenario}"); } catch (IOException) { }
        // perf --control fifo: sample only the selected scenario window.
        var ctl = Environment.GetEnvironmentVariable("PERF_CTL");
        if (ctl != null && Environment.GetEnvironmentVariable("PERF_SCENARIO") == scenario)
        {
            using (var writer = new StreamWriter(ctl)) writer.Write(kind == "begin" ? "enable\n" : "disable\n");
            using var reader = new StreamReader(Environment.GetEnvironmentVariable("PERF_ACK")!);
            reader.ReadLine();
        }
        if (kind != "begin") Log.End(scenario);
    }
}
