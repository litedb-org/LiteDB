using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Diagnostics.Tracing.Etlx;

// perf-3145 diagnostic decoder. Offline only. Samples are EventPipe thread-time samples (about 1 ms per thread),
// not CPU cycles: a thread blocked in a syscall is sampled as "external". Inlined methods do not appear.
var etlx = TraceLog.CreateFromEventPipeDataFile(args[0]);
using var log = new TraceLog(etlx);
var rows = new List<object>();
var waitPattern = new Regex(@"WaitOne|WaitHandle|Monitor\.Wait|Thread\.Sleep|LowLevelLifoSemaphore|SemaphoreSlim\.Wait|ManualResetEventSlim\.Wait|WaitForSignal|PortableThreadPool\.WorkerThread|LowLevelSpinWaiter|Thread\.Join|Task\.Wait|SpinWait|WaitSubsystem|ThreadPoolWorkQueue\.Dispatch|GateThread|TimerQueue|EventPipe|DiagnosticServer|Finalizer", RegexOptions.Compiled);
var buckets = new (string name, Regex pattern)[]
{
    ("sync", new Regex(@"FlushFileBuffers|FlushToDisk|Fsync|FSync|fsync|fdatasync|NativeFileSync|DurableFlush|Flush\(bool\)|Flush\(Boolean\)|FlushOSBuffer", RegexOptions.Compiled)),
    ("truncate", new Regex(@"SetLength|ftruncate|FTruncate|SetFileInformationByHandle|SetEndOfFile", RegexOptions.Compiled)),
    ("file-write", new Regex(@"RandomAccess\.Write|WriteAtOffset|FileStream\.Write|Strategy\.Write|WriteFile|pwrite|PWrite|WriteCore", RegexOptions.Compiled)),
    ("file-read", new Regex(@"RandomAccess\.Read|ReadAtOffset|FileStream\.Read|Strategy\.Read|ReadFile|pread|PRead|ReadCore", RegexOptions.Compiled)),
    ("gc", new Regex(@"GarbageCollect|GCHeap|PollGC|gc_heap|WKS::|SVR::", RegexOptions.Compiled)),
};
string scenario = null;
int mainThread = -1;
double begin = 0, gcBegin = -1, gcMs = 0;
long gcCount = 0;
var threadSamples = new Dictionary<string, long>();
var threadBusy = new Dictionary<string, long>();
var otherInclusive = new Dictionary<string, long>();
long mainSamples = 0, mainExternal = 0, missing = 0;
var inclusive = new Dictionary<string, long>();
var exclusive = new Dictionary<string, long>();
var bucketCounts = new Dictionary<string, long>();
var bucketInclusive = new Dictionary<string, Dictionary<string, long>>();
var stacks = new Dictionary<string, long>();
void Add(Dictionary<string, long> table, string key, long n = 1) => table[key] = table.GetValueOrDefault(key) + n;
foreach (var e in log.Events)
{
    if (e.ProviderName == "LiteDB-ScenarioProfile")
    {
        if ((int)e.ID == 1)
        {
            scenario = (string)e.PayloadValue(0);
            mainThread = e.ThreadID;
            begin = e.TimeStampRelativeMSec;
            gcBegin = -1; gcMs = 0; gcCount = 0;
            threadSamples.Clear(); threadBusy.Clear(); otherInclusive.Clear();
            mainSamples = mainExternal = missing = 0;
            inclusive.Clear(); exclusive.Clear(); bucketCounts.Clear(); bucketInclusive.Clear(); stacks.Clear();
        }
        else if ((int)e.ID == 2 && scenario != null)
        {
            rows.Add(new
            {
                scenario, elapsedMs = e.TimeStampRelativeMSec - begin, mainThread, mainSamples, mainExternal, missing,
                gcCount, gcMs,
                threadSamples = new Dictionary<string, long>(threadSamples),
                threadBusySamples = new Dictionary<string, long>(threadBusy),
                buckets = new Dictionary<string, long>(bucketCounts),
                bucketTopFrames = bucketInclusive.ToDictionary(p => p.Key, p => p.Value.OrderByDescending(x => x.Value).Take(40).ToDictionary(x => x.Key, x => x.Value)),
                inclusive = inclusive.OrderByDescending(p => p.Value).Take(400).ToDictionary(p => p.Key, p => p.Value),
                exclusive = exclusive.OrderByDescending(p => p.Value).Take(200).ToDictionary(p => p.Key, p => p.Value),
                otherThreadsBusyInclusive = otherInclusive.OrderByDescending(p => p.Value).Take(150).ToDictionary(p => p.Key, p => p.Value),
                topStacks = stacks.OrderByDescending(p => p.Value).Take(150).Select(p => new { count = p.Value, stack = p.Key }).ToArray(),
            });
            scenario = null;
        }
        continue;
    }
    if (scenario == null) continue;
    if (e.ProviderName == "Microsoft-Windows-DotNETRuntime")
    {
        if (e.EventName.StartsWith("GC/SuspendEEStart")) gcBegin = e.TimeStampRelativeMSec;
        else if (e.EventName.StartsWith("GC/RestartEEStop") && gcBegin >= 0) { gcMs += e.TimeStampRelativeMSec - gcBegin; gcBegin = -1; }
        else if (e.EventName == "GC/Start") gcCount++;
        continue;
    }
    if (e.ProviderName != "Microsoft-DotNETCore-SampleProfiler") continue;
    var thread = e.ThreadID;
    Add(threadSamples, thread.ToString());
    var stack = e.CallStack();
    if (stack == null) { if (thread == mainThread) missing++; continue; }
    var names = new List<string>();
    for (var s = stack; s != null; s = s.Caller)
    {
        var name = s.CodeAddress.FullMethodName;
        if (string.IsNullOrEmpty(name)) name = "?" + s.CodeAddress.ModuleName;
        names.Add(name);
    }
    var joined = string.Join("|", names);
    if (thread != mainThread)
    {
        if (waitPattern.IsMatch(names[0]) || (names.Count > 1 && waitPattern.IsMatch(names[1])) || joined.Contains("WaitOne") || joined.Contains("LowLevelLifoSemaphore")) continue;
        Add(threadBusy, thread.ToString());
        foreach (var n in new HashSet<string>(names)) Add(otherInclusive, n);
        continue;
    }
    mainSamples++;
    // Payload 0 is the sample type: 1 = external (native/blocked), 2 = managed.
    try { if (Convert.ToInt32(e.PayloadValue(0)) == 1) mainExternal++; } catch { }
    Add(exclusive, names[0]);
    foreach (var n in new HashSet<string>(names)) Add(inclusive, n);
    var bucket = "cpu-other";
    foreach (var (bn, pattern) in buckets) if (pattern.IsMatch(joined)) { bucket = bn; break; }
    Add(bucketCounts, bucket);
    if (!bucketInclusive.TryGetValue(bucket, out var bi)) bucketInclusive[bucket] = bi = new Dictionary<string, long>();
    foreach (var n in new HashSet<string>(names)) Add(bi, n);
    Add(stacks, string.Join("\n", names.Take(25)));
}
File.WriteAllText(args[1], JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
if (rows.Count == 0) throw new Exception("No scenario boundaries decoded");
