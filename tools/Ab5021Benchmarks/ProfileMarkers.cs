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

    // strace marker: a stat of a path that never exists, visible with -e trace=%stat.
    internal static void Mark(string kind, string scenario)
    {
        if (!Enabled) return;
        if (kind == "begin") Log.Begin(scenario); else Log.End(scenario);
        File.Exists($"/litedb-marker-{kind}-{scenario}");
    }
}
