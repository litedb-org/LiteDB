using System.Diagnostics;
using System.Diagnostics.Tracing;
using Microsoft.Diagnostics.NETCore.Client;

namespace AllocationReport;

internal sealed record RunSample(long threadBytes, long processBytes, int gen0, int gen1, int gen2, double milliseconds);

/// <summary>
/// One measured window. A full collection removes inherited garbage, then a forced blocking gen0
/// collection retires every allocation context with exact accounting, so the thread counter moves
/// only when this thread allocates (litedb-org/LiteDB#3159: a background GC otherwise voids the
/// unused tail of the context and the counter jumps by up to 8 KB).
/// </summary>
internal static class Window
{
    public static RunSample Measure(Action body)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        var gen0 = GC.CollectionCount(0);
        var gen1 = GC.CollectionCount(1);
        var gen2 = GC.CollectionCount(2);
        var process = GC.GetTotalAllocatedBytes(precise: true);
        var thread = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        body();
        watch.Stop();
        var threadAfter = GC.GetAllocatedBytesForCurrentThread();
        var processAfter = GC.GetTotalAllocatedBytes(precise: true);
        return new RunSample(threadAfter - thread, processAfter - process,
            GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2,
            watch.Elapsed.TotalMilliseconds);
    }
}

/// <summary>
/// An EventPipe session on this process, written to a .nettrace file for AllocAnalyzer. It enables
/// stack-carrying allocation events: AllocationTick (about one per 100 KB, unbiased by type) and
/// GCSampledObjectAllocationHigh (per-type buckets with object counts), plus type names and
/// method rundown. It slows allocation sharply; never combine it with the measured windows.
/// The runtime emits sampled allocation events only when the keyword was already enabled at
/// process start, so trace mode also needs the startup session from the workflow:
/// DOTNET_EnableEventPipe=1, DOTNET_EventPipeOutputPath=&lt;trace dir&gt;/process.nettrace,
/// DOTNET_EventPipeConfig=Microsoft-Windows-DotNETRuntime:0x1280000:5. Its file also carries the type
/// names (a type is logged once per process), which AllocAnalyzer reads first.
/// </summary>
internal sealed class AllocationTrace : IDisposable
{
    private const long GcKeyword = 0x1;
    private const long LoaderKeyword = 0x8;
    private const long JitKeyword = 0x10;
    private const long TypeKeyword = 0x80000;
    private const long SampledObjectAllocationHighKeyword = 0x200000;
    private const long TypeNamesKeyword = 0x1000000;

    private readonly EventPipeSession _session;
    private readonly FileStream _file;
    private readonly Task _copy;

    private AllocationTrace(string path)
    {
        var client = new DiagnosticsClient(Environment.ProcessId);
        var providers = new[]
        {
            new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Verbose,
                GcKeyword | LoaderKeyword | JitKeyword | TypeKeyword | SampledObjectAllocationHighKeyword | TypeNamesKeyword)
        };
        _session = client.StartEventPipeSession(providers, requestRundown: true, circularBufferMB: 1024);
        _file = File.Create(path);
        _copy = Task.Run(() => _session.EventStream.CopyTo(_file));
    }

    public static AllocationTrace Start(string path) => new(path);

    public void Dispose()
    {
        _session.Stop();
        _copy.Wait();
        _file.Dispose();
        _session.Dispose();
    }
}
