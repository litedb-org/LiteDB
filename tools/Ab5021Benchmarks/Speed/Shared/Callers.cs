using System.Collections.Concurrent;
using System.Diagnostics;

namespace SpeedReport;

/// <summary>
/// One caller: repeats one operation, one at a time, until the deadline. As a thread it loops; on the thread pool
/// every operation is a separate work item in the global queue, like the requests of a web server, and the latency
/// includes the wait for a pool thread. A refused operation is counted, then the caller pauses for a millisecond.
/// </summary>
internal sealed class Caller : IThreadPoolWorkItem
{
    private readonly Action<int, int> _operation;
    private readonly CallerRun _run;
    private readonly List<long> _latencies = new();
    private int _next;
    private long _issued;

    public Caller(int index, Action<int, int> operation, CallerRun run)
    {
        Index = index;
        _operation = operation;
        _run = run;
    }

    public int Index { get; }
    public IReadOnlyList<long> Latencies => _latencies;

    /// <summary>Sequence numbers whose operation reported success.</summary>
    public List<int> Succeeded { get; } = new();
    public Dictionary<string, int> Failures { get; } = new();

    /// <summary>Successes before the deadline. Operations still waiting then finish later and are left out of the rate.</summary>
    public int InTime { get; private set; }

    public void Loop()
    {
        while (_run.Running)
        {
            _issued = Stopwatch.GetTimestamp();
            if (!TryOperation()) Thread.Sleep(1);
        }
        _run.Finished.Signal();
    }

    public void Issue()
    {
        _issued = Stopwatch.GetTimestamp();
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    void IThreadPoolWorkItem.Execute()
    {
        var succeeded = TryOperation();
        if (!_run.Running) _run.Finished.Signal();
        else if (succeeded) Issue();
        else Task.Delay(1).ContinueWith(_ => Issue(), TaskScheduler.Default);
    }

    private bool TryOperation()
    {
        var sequence = _next++;
        try
        {
            _operation(Index, sequence);
            _latencies.Add(Stopwatch.GetTimestamp() - _issued);
            Succeeded.Add(sequence);
            if (_run.Running) InTime++;
            return true;
        }
        catch (Exception ex)
        {
            var reason = CallerRun.Describe(ex);
            Failures[reason] = Failures.GetValueOrDefault(reason) + 1;
            return false;
        }
    }
}

/// <summary>Starts all callers together and samples the thread count of the process while they run.</summary>
internal sealed class CallerRun
{
    private long _deadline;

    public CountdownEvent Finished { get; }
    public Caller[] Callers { get; }
    /// <summary>Until the last caller finished; longer than the requested duration.</summary>
    public double Seconds { get; private set; }

    /// <summary>Processor time of the whole process, and how often a thread had to wait for a monitor.</summary>
    public double CpuSeconds { get; private set; }
    public long LockContentions { get; private set; }
    public int MaxThreads { get; private set; }
    public int MaxPoolThreads { get; private set; }
    public bool Running => Stopwatch.GetTimestamp() < Volatile.Read(ref _deadline);

    public CallerRun(int callers, Action<int, int> operation)
    {
        Finished = new CountdownEvent(callers);
        Callers = Enumerable.Range(0, callers).Select(i => new Caller(i, operation, this)).ToArray();
    }

    public void Execute(bool pool, TimeSpan duration)
    {
        using var start = new ManualResetEventSlim();
        using var ready = new CountdownEvent(pool ? 1 : Callers.Length);
        var threads = pool ? Array.Empty<Thread>() : Callers.Select(caller => new Thread(() =>
        {
            ready.Signal();
            start.Wait();
            caller.Loop();
        })).ToArray();
        foreach (var thread in threads) thread.Start();
        if (pool) ready.Signal();
        ready.Wait();
        using var sampled = new ManualResetEventSlim();
        var sampler = new Thread(() =>
        {
            do
            {
                MaxThreads = Math.Max(MaxThreads, ThreadCount());
                MaxPoolThreads = Math.Max(MaxPoolThreads, ThreadPool.ThreadCount);
            } while (!sampled.Wait(50));
        });
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        sampler.Start();
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var contentions = Monitor.LockContentionCount;
        var started = Stopwatch.GetTimestamp();
        Volatile.Write(ref _deadline, started + (long)(duration.TotalSeconds * Stopwatch.Frequency));
        start.Set();
        if (pool) foreach (var caller in Callers) caller.Issue();
        Finished.Wait();
        Seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        process.Refresh();
        CpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds;
        LockContentions = Monitor.LockContentionCount - contentions;
        sampled.Set();
        sampler.Join();
        foreach (var thread in threads) thread.Join();
    }

    /// <summary>A stable name for a failure: no ids, names or numbers that differ per call.</summary>
    public static string Describe(Exception ex)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(ex.Message, "[0-9]+|'[^']*'", "#");
        return ex.GetType().Name + (ex is LiteDB.LiteException lite ? $" {lite.ErrorCode}" : "") + ": " + (text.Length > 120 ? text[..120] : text);
    }

    private static int ThreadCount()
    {
        if (OperatingSystem.IsLinux())
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
                if (line.StartsWith("Threads:", StringComparison.Ordinal)) return int.Parse(line.AsSpan(8));
        }
        using var process = Process.GetCurrentProcess();
        return process.Threads.Count;
    }
}
