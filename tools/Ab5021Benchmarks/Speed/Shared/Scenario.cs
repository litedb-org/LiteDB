using System.Diagnostics;
using System.Runtime;

namespace SpeedReport;

/// <summary>
/// One timed loop. Slot 0 is the warmup, later slots are the measured windows; every slot does the same
/// amount of work on other keys. The same slot is the same work in every process and library.
/// </summary>
internal sealed class Scenario
{
    public Scenario(string name, int ops, int docsPerOp, Action<int> execute)
    {
        Name = name;
        Ops = ops;
        DocsPerOp = docsPerOp;
        Execute = execute;
    }

    public string Name { get; }

    /// <summary>Operations in one window (the divisor for the time per operation).</summary>
    public int Ops { get; }
    public int DocsPerOp { get; }

    /// <summary>Untimed: builds the arguments of a slot.</summary>
    public Action<int> Prepare { get; init; } = _ => { };
    public Action<int> Execute { get; }

    /// <summary>Untimed: checks what a write stored.</summary>
    public Action<int> Verify { get; init; } = _ => { };
}

/// <param name="jittedMethods">Methods the runtime compiled on this thread inside the window; compiled expressions count.</param>
internal sealed record WindowSample(double milliseconds, long jittedMethods, double jitMilliseconds, long allocatedBytes)
{
    /// <summary>How much the log grew. Not meaningful when a checkpoint ran inside the window.</summary>
    public long logBytes { get; init; }
}

internal sealed record ScenarioResult(string scenario, int ops, int docsPerOp, List<WindowSample> windows);

internal static class Window
{
    public static WindowSample Measure(Action body)
    {
        // Same normalisation as the Phase 1 gate (ScenarioMeasurement.cs): no garbage is inherited.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var methods = JitInfo.GetCompiledMethodCount(currentThread: true);
        var jit = JitInfo.GetCompilationTime(currentThread: true);
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var watch = Stopwatch.StartNew();
        body();
        watch.Stop();
        return new WindowSample(watch.Elapsed.TotalMilliseconds,
            JitInfo.GetCompiledMethodCount(currentThread: true) - methods,
            (JitInfo.GetCompilationTime(currentThread: true) - jit).TotalMilliseconds,
            GC.GetTotalAllocatedBytes(precise: true) - allocated);
    }
}

/// <summary>Raised when a scenario returns a wrong result; a broken workload is never reported.</summary>
internal static class Check
{
    public static void That(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException("Workload check failed: " + what);
    }
}
