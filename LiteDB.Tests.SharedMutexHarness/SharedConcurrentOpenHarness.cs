using System.Collections.Concurrent;
using System.Diagnostics;
using LiteDB;

// Many threads of one fresh process open Shared connections at once, each to
// its own database: the volume policy runs under that database's mutex, so only
// connections to different databases reach it concurrently. A connection's
// second operation attaches coordination, which is where the policy runs (every
// connection below reaches it: a write followed by reads).
// A process-global native race on this path kills the process, so the parent
// can only observe it from outside: a missing "done" line and a non-zero exit.
// A round that stalls instead is explained by the watchdog below: past
// WatchdogFirst it writes each thread's stage to stderr, which the parent
// reports when its Expect budget runs out.
internal static class SharedConcurrentOpenHarness
{
    internal static bool TryRun(string mode, string directory, string[] args)
    {
        if (mode != "concurrent-open" && mode != "concurrent-mounts-control") return false;
        var run = Stopwatch.StartNew();
        var shape = args[4].Split(':');
        var threads = int.Parse(shape[0]);
        var duration = TimeSpan.FromMilliseconds(int.Parse(shape[1]));
        Directory.CreateDirectory(directory);
        var files = Enumerable.Range(0, threads).Select(index => Path.Combine(directory, "t" + index + ".db")).ToArray();
        var progress = new Progress(threads, run);
        // A dedicated thread, not a pool timer: a starved thread pool is one of the stalls it must explain.
        // Never disposed: the watchdog may still be waiting on it when this method returns.
        var stop = new ManualResetEventSlim();
        new Thread(() =>
        {
            if (stop.Wait(WatchdogFirst)) return;
            var captures = 0;
            do
            {
                progress.Report();
                // Repro scratch only (v6/wip-legacy-stall-repro): managed stacks of every thread while stalled.
                if (captures++ < 2) ReproStacks.Capture(directory);
            } while (!stop.Wait(WatchdogEvery));
        }) { IsBackground = true, Name = "concurrent-open watchdog" }.Start();
        progress.Phase("seed");
        // Seed through Direct mode: it never runs the Shared volume policy, so the
        // threads below still make this process's first concurrent policy calls.
        foreach (var file in files)
            using (var seed = new LiteDatabase(new ConnectionString { Filename = file, Connection = ConnectionType.Direct }))
                seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
        progress.Phase("workers");
        using var start = new Barrier(threads);
        var failures = new ConcurrentQueue<Exception>();
        long operations = 0;
        var workers = Enumerable.Range(0, threads).Select(index => new Thread(() =>
        {
            try
            {
                progress.Stage(index, "barrier");
                start.SignalAndWait();
                var clock = Stopwatch.StartNew();
                do
                {
                    if (mode == "concurrent-open")
                    {
                        progress.Stage(index, "open");
                        var connection = new ConnectionString { Filename = files[index], Connection = ConnectionType.Shared };
                        if (ReproStacks.ForceLegacy) connection.SharedOneFile = false;
                        var database = new LiteDatabase(connection);
                        try
                        {
                            var docs = database.GetCollection("docs");
                            progress.Stage(index, "upsert");
                            docs.Upsert(new BsonDocument { ["_id"] = 2, ["at"] = operations });
                            for (var read = 0; read < 3; read++)
                            {
                                progress.Stage(index, "read" + read);
                                docs.FindById(1);
                            }
                        }
                        finally
                        {
                            progress.Stage(index, "dispose");
                            database.Dispose();
                        }
                    }
                    else
                    {
                        progress.Stage(index, "probe");
                        PreFixVolumeProbe(files[index]);
                    }
                    progress.Completed(index);
                    Interlocked.Increment(ref operations);
                } while (clock.Elapsed < duration);
                progress.Stage(index, "finished");
            }
            catch (Exception error)
            {
                progress.Stage(index, "failed: " + error.GetType().Name);
                failures.Enqueue(error);
            }
        }) { IsBackground = true }).ToList();
        workers.ForEach(worker => worker.Start());
        workers.ForEach(worker => worker.Join());
        progress.Phase("joined");
        stop.Set();
        if (!failures.IsEmpty) throw new AggregateException(failures);
        var mapped = Directory.GetFiles(directory, "*-shm").Length;
        if (ReproStacks.ForceLegacy && mapped > 0) throw new InvalidOperationException($"legacy forced but {mapped} -shm files exist");
        Console.Error.WriteLine($"operations={operations} runtime={Environment.Version} forceLegacy={ReproStacks.ForceLegacy} shm={mapped}");
        Console.WriteLine("done");
        return true;
    }

    private static readonly TimeSpan WatchdogFirst = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan WatchdogEvery = TimeSpan.FromSeconds(4);

    // Diagnostics only: where each worker is, so a stalled round shows whether one
    // connection step hangs (others finished) or the whole process crawls (all slow).
    private sealed class Progress
    {
        private readonly Stopwatch _run;
        private readonly string[] _stage;
        private readonly long[] _since;
        private readonly int[] _completed;
        private string _phase = "start";
        private long _phaseSince;

        internal Progress(int threads, Stopwatch run)
        {
            _run = run;
            _stage = Enumerable.Repeat("created", threads).ToArray();
            _since = new long[threads];
            _completed = new int[threads];
        }

        internal void Phase(string phase)
        {
            Volatile.Write(ref _phaseSince, _run.ElapsedMilliseconds);
            Volatile.Write(ref _phase, phase);
        }

        internal void Stage(int thread, string stage)
        {
            Volatile.Write(ref _since[thread], _run.ElapsedMilliseconds);
            Volatile.Write(ref _stage[thread], stage);
        }

        internal void Completed(int thread) => Interlocked.Increment(ref _completed[thread]);

        internal void Report()
        {
            try { Write(); }
            catch (Exception error) { Console.Error.WriteLine("[watchdog] report failed: " + error.Message); }
        }

        private void Write()
        {
            var now = _run.ElapsedMilliseconds;
            using var self = Process.GetCurrentProcess();
            var text = new System.Text.StringBuilder()
                .Append($"[watchdog {now} ms] phase={Volatile.Read(ref _phase)} for {now - Volatile.Read(ref _phaseSince)} ms; ")
                .Append($"cpu={self.TotalProcessorTime.TotalMilliseconds:F0} ms; os threads={self.Threads.Count}; ")
                .Append($"pool threads={ThreadPool.ThreadCount} pending={ThreadPool.PendingWorkItemCount} completed={ThreadPool.CompletedWorkItemCount}; ")
                .Append($"lock contentions={Monitor.LockContentionCount}; gen2={GC.CollectionCount(2)}")
                .AppendLine();
            for (var i = 0; i < _stage.Length; i++)
                text.Append($"  t{i}: {Volatile.Read(ref _stage[i])} for {Math.Max(0, now - Volatile.Read(ref _since[i]))} ms, " +
                    $"completed={Volatile.Read(ref _completed[i])}").AppendLine();
            Console.Error.Write(text.ToString());
            Console.Error.Flush();
        }
    }

    // Diagnostic control only: the body SharedCoordinationPolicy.VolumeFailure had
    // before it stopped enumerating mounts (dev e80e43e6e). It shows whether this runner
    // and runtime reproduce the libc getmntinfo race under the same stress shape.
    private static void PreFixVolumeProbe(string filename)
    {
        var drive = DriveInfo.GetDrives().Where(d => filename.StartsWith(
            d.RootDirectory.FullName.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .OrderByDescending(d => d.RootDirectory.FullName.Length).FirstOrDefault();
        _ = drive != null && drive.DriveType == DriveType.Fixed && drive.DriveFormat.Length > 0;
    }
}

// Repro scratch only (v6/wip-legacy-stall-repro). LITEDB_REPRO_FORCE_LEGACY=1 forces the legacy
// Shared protocol (SharedOneFile=false) on qualified platforms. LITEDB_REPRO_DOTNET_STACK names a
// dotnet-stack executable: the watchdog runs it against this process and writes the report to
// LITEDB_SHARED_DIAGNOSTICS (uploaded) and a short pointer to stderr.
internal static class ReproStacks
{
    internal static readonly bool ForceLegacy = Environment.GetEnvironmentVariable("LITEDB_REPRO_FORCE_LEGACY") == "1";

    internal static void Capture(string directory)
    {
        var tool = Environment.GetEnvironmentVariable("LITEDB_REPRO_DOTNET_STACK");
        if (string.IsNullOrWhiteSpace(tool)) return;
        try
        {
            var start = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("report");
            start.ArgumentList.Add("-p");
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            // The tool is an x64 apphost: never let this (possibly x86) child's runtime settings leak in.
            start.Environment.Remove("DOTNET_ROLL_FORWARD");
            start.Environment["DOTNET_ROLL_FORWARD"] = "Major";
            var root = Environment.GetEnvironmentVariable("LITEDB_REPRO_DOTNET_ROOT");
            if (!string.IsNullOrEmpty(root)) { start.Environment["DOTNET_ROOT"] = root; start.Environment["DOTNET_ROOT_X64"] = root; }
            var clock = Stopwatch.StartNew();
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000)) { try { process.Kill(); } catch { } }
            var text = (output.Wait(5000) ? output.Result : "") + (errors.Wait(5000) ? errors.Result : "");
            var diagnostics = Environment.GetEnvironmentVariable("LITEDB_SHARED_DIAGNOSTICS") ?? directory;
            Directory.CreateDirectory(diagnostics);
            var file = Path.Combine(diagnostics, $"stacks-{Environment.ProcessId}-{DateTime.UtcNow:HHmmssfff}.txt");
            File.WriteAllText(file, $"dir={directory}{Environment.NewLine}{text}");
            Console.Error.WriteLine($"[repro-stacks] {clock.ElapsedMilliseconds} ms, {text.Length} chars -> {file}");
        }
        catch (Exception error) { Console.Error.WriteLine("[repro-stacks] failed: " + error.Message); }
    }
}
