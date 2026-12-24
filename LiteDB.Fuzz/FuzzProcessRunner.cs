using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace LiteDB.Fuzz;

internal static class FuzzProcessRunner
{
    private static readonly object ConsoleLock = new();
    internal static readonly int MaxParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount, 4));
    private static readonly SemaphoreSlim ProcessSlots = new(MaxParallelism);
    // Workers merge into the shared corpus files under the artifact root one at a time.
    private static readonly object CorpusLock = new();

    internal static async Task<IReadOnlyList<RunResult>> RunEpochsAsync(
        IFuzzTarget target, FuzzOptions options, int worker, TimeSpan? allocatedDuration = null,
        DateTimeOffset? campaignDeadline = null)
    {
        await ProcessSlots.WaitAsync();
        try
        {
            if (!allocatedDuration.HasValue)
            {
                // A count-bound run is one epoch: the same budget gates, before it starts. A corpus replay
                // queued behind others must not start once its duration campaign's deadline has passed.
                if (DateTimeOffset.UtcNow >= campaignDeadline)
                    return new[] { TimeStop(target, options, worker) };
                if (BudgetReached(options, target, worker))
                    return new[] { BudgetStop(target, options) };
                var result = await RunCoreAsync(target, options, worker, 0, null, options.InputFile);
                if (options.DeterminismCheck && result.Passed)
                    result = await VerifyDeterminismAsync(target, options, worker, result);
                return new[] { result };
            }

            var results = new List<RunResult>();
            var deadline = DateTimeOffset.UtcNow + allocatedDuration.Value;
            // A shard that waited for its slot behind overrunning epochs ends with the campaign, so the
            // overruns do not add up past the total budget.
            if (campaignDeadline < deadline) deadline = campaignDeadline.Value;
            for (var epoch = 0; ; epoch++)
            {
                var remaining = deadline - DateTimeOffset.UtcNow;
                var duration = remaining < options.EpochDuration ? remaining : options.EpochDuration;
                if (duration < TimeSpan.FromMilliseconds(100))
                {
                    // A shard that never ran must not count as a passed campaign.
                    if (epoch == 0) results.Add(TimeStop(target, options, worker));
                    break;
                }
                if (BudgetReached(options, target, worker))
                {
                    // A shard that never ran must not count as a passed campaign.
                    if (epoch == 0) results.Add(BudgetStop(target, options));
                    break;
                }
                var result = await RunCoreAsync(target, options, worker, epoch, duration, null);
                if (result.BudgetStopped)
                {
                    // The shared root filled while this epoch ran; it stops like an epoch that never started.
                    results.Add(result);
                    break;
                }
                if (!result.Passed) result = FuzzFindingRegistry.Classify(result);
                else
                {
                    result = CompactPassedEpoch(result, options);
                    // Its scratch allowance was kept until the epoch was merged and pruned.
                    FuzzArtifactBudget.For(options, MaxParallelism)?.Unregister(result.Directory);
                }
                results.Add(result);
                if (!ShouldContinueDiscovery(result)) break;
            }
            return results;
        }
        finally { ProcessSlots.Release(); }
    }

    /// <summary>
    /// Fold a passed epoch into the retained corpora and drop its bulky files now rather than at
    /// campaign end, so disk use stays proportional to one epoch instead of the whole campaign.
    /// </summary>
    private static RunResult CompactPassedEpoch(RunResult result, FuzzOptions options)
    {
        lock (CorpusLock)
        {
            FuzzArtifacts.MergeInterestingCorpus(new[] { result }, options.ArtifactDirectory);
            if (options.CoverageGuided) FuzzArtifacts.MergeCoverageCorpus(new[] { result }, options.ArtifactDirectory);
            if (result.PruneSuccessfulArtifacts) FuzzArtifacts.PruneSuccessfulDurationRun(result.Directory);
        }
        return result with { Compacted = true };
    }

    private static RunResult BudgetStop(IFuzzTarget target, FuzzOptions options) =>
        new(target.Name, options.Seed, options.ArtifactDirectory, Passed: false, BudgetStopped: true);

    /// <summary>
    /// Finished corpus replays keep their exemption until the campaign ends: their bytes never make the
    /// pre-epoch gate refuse a shard, as when they replayed after the shards. Replayed first, their output
    /// (about 2 GB on a v6 nightly-equivalent run) otherwise counted as retained and budget-stopped every shard.
    /// </summary>
    internal static void KeepOutOfArtifactBudget(FuzzOptions options, IEnumerable<RunResult> corpusResults)
    {
        var budget = FuzzArtifactBudget.For(options, MaxParallelism);
        if (budget == null) return;
        var root = Path.GetFullPath(options.ArtifactDirectory);
        foreach (var result in corpusResults.Where(result => Directory.Exists(result.Directory) &&
            !string.Equals(Path.GetFullPath(result.Directory).TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal)))
            budget.Register(result.Directory, exempt: true);
    }

    private static RunResult TimeStop(IFuzzTarget target, FuzzOptions options, int worker)
    {
        lock (ConsoleLock)
        {
            Console.WriteLine($"TIME BUDGET spent before {target.Name} seed={options.Seed} worker {worker} " +
                "could start.");
        }
        return BudgetStop(target, options);
    }

    private static bool BudgetReached(FuzzOptions options, IFuzzTarget target, int worker)
    {
        var budget = options.MaxArtifactBytes > 0 ? FuzzArtifactBudget.For(options, MaxParallelism) : null;
        if (budget == null || !budget.Exhausted()) return false;
        var used = budget.Accounted;
        lock (ConsoleLock)
        {
            Console.WriteLine($"ARTIFACT BUDGET {options.MaxArtifactBytes / (1024 * 1024)} MB reached " +
                $"({used / (1024 * 1024)} MB in {options.ArtifactDirectory}); no further epochs for {target.Name} worker {worker}.");
        }
        return true;
    }

    private static async Task<RunResult> VerifyDeterminismAsync(
        IFuzzTarget target, FuzzOptions options, int worker, RunResult original)
    {
        var input = Path.Combine(original.Directory, "input.bin");
        var repeated = await RunCoreAsync(target, options, worker, 0, null, input, "determinism");
        if (!repeated.Passed) return repeated;
        var firstHash = TraceHash(original.Directory);
        var secondHash = TraceHash(repeated.Directory);
        if (firstHash == secondHash) return original;

        var path = Path.Combine(original.Directory, "determinism-failure.json");
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(new
        {
            failureId = $"NONDETERMINISTIC_{target.Name.ToUpperInvariant().Replace('-', '_')}",
            firstHash,
            secondHash,
            repeated.Directory
        }, new JsonSerializerOptions { WriteIndented = true }));
        return original with { Passed = false };
    }

    private static async Task<RunResult> RunCoreAsync(IFuzzTarget target, FuzzOptions options, int worker,
        int epoch, TimeSpan? duration, string input, string suffix = null)
    {
        var seed = unchecked(options.Seed + worker * 1_000_003 + epoch * 104_729);
        var directory = FuzzArtifacts.CreateRunDirectory(options.ArtifactDirectory,
            suffix == null ? target.Name : $"{target.Name}-{suffix}", seed, worker);
        Directory.CreateDirectory(directory);
        var heartbeat = Path.Combine(directory, "heartbeat.txt");
        var start = CreateStartInfo(options.CoverageGuided, directory);
        Add("--child", "target");
        Add("--target", target.Name);
        Add("--seed", seed.ToString(CultureInfo.InvariantCulture));
        Add("--count", options.Count.ToString(CultureInfo.InvariantCulture));
        Add("--worker-id", worker.ToString(CultureInfo.InvariantCulture));
        Add("--artifact-dir", options.ArtifactDirectory);
        Add("--run-directory", directory);
        Add("--heartbeat", heartbeat);
        if (input != null) Add("--input", input);
        if (options.ExpectedInputHash != null) Add("--expected-input-hash", options.ExpectedInputHash);
        if (options.ExpectedTraceHash != null) Add("--expected-trace-hash", options.ExpectedTraceHash);
        if (duration.HasValue) Add("--duration", duration.Value.ToString("c", CultureInfo.InvariantCulture));
        Add("--hang-timeout", options.HangTimeout.ToString("c", CultureInfo.InvariantCulture));
        Add("--minimization-timeout", options.MinimizationTimeout.ToString("c", CultureInfo.InvariantCulture));
        if (options.DurationReplay) start.ArgumentList.Add("--duration-mode");

        // A corpus run is tracked under its parent's budget (its bytes are in the same root) but only the
        // invocation's own runs are polled, stopped and blamed.
        var budget = FuzzArtifactBudget.For(options, MaxParallelism);
        var enforced = options.MaxArtifactBytes > 0;
        budget?.Register(directory, exempt: !enforced);
        var compacting = false;
        try
        {
            var result = await RunProcessAsync(target, options, seed, directory, heartbeat, start, duration, input,
                enforced ? budget : null);
            // A passed duration epoch still holds its last step's databases until RunEpochsAsync merges and
            // prunes it. Keep its allowance (never as a victim) until then, so that cleanup-pending bytes
            // do not get another run stopped.
            compacting = enforced && result.Passed && result.PruneSuccessfulArtifacts;
            if (compacting) budget.Retire(directory);
            return result;
        }
        finally
        {
            if (!compacting) budget?.Unregister(directory);
        }

        void Add(string name, string value)
        {
            start.ArgumentList.Add(name);
            start.ArgumentList.Add(value);
        }
    }

    private static async Task<RunResult> RunProcessAsync(IFuzzTarget target, FuzzOptions options, int seed,
        string directory, string heartbeat, ProcessStartInfo start, TimeSpan? duration, string input,
        FuzzArtifactBudget budget)
    {
        var started = DateTimeOffset.UtcNow;
        using var process = Process.Start(start) ??
            throw new InvalidOperationException($"Could not start isolated target {target.Name}.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        var exitTask = process.WaitForExitAsync();
        var lastProgress = started;
        var hung = false;
        var verdict = FuzzBudgetVerdict.Continue;
        while (!exitTask.IsCompleted)
        {
            await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(2)));
            if (File.Exists(heartbeat)) lastProgress = File.GetLastWriteTimeUtc(heartbeat);
            var silent = DateTimeOffset.UtcNow - lastProgress;
            if (silent <= options.HangTimeout)
            {
                if (budget == null || exitTask.IsCompleted) continue;
                // The whole root, every active run included, is held to the budget. A run that has stopped
                // making progress may be hanging: its verdict waits, so the hang watchdog captures it as a
                // hang (dump, HANG_<target>) instead of the budget deleting or relabelling it.
                var assigned = budget.Poll(directory);
                if (assigned == FuzzBudgetVerdict.Continue || silent > options.HangTimeout / 2) continue;
                verdict = assigned;
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                break;
            }
            hung = true;
            await TryCaptureDumpAsync(process, Path.Combine(directory, "hang.dmp"), HangDumpType(options));
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            break;
        }
        await exitTask;
        // A child can exit between two polls. A passed count-bound run keeps everything it wrote, so it is
        // judged once more now, which also delivers a verdict another poll already assigned to it, and does not
        // depend on another run's pending stop. A passed duration epoch is pruned right after, and a failed run
        // keeps its own identity.
        if (budget != null && verdict == FuzzBudgetVerdict.Continue && !duration.HasValue && !hung &&
            process.ExitCode == 0)
            verdict = budget.JudgeFinished(directory);
        var output = await outputTask;
        var error = await errorTask;
        lock (ConsoleLock)
        {
            if (output.Length != 0) Console.Out.Write(output);
            if (error.Length != 0) Console.Error.Write(error);
        }

        if (verdict != FuzzBudgetVerdict.Continue && FuzzArtifacts.RecordedFailureId(directory) != null)
        {
            // The run had already recorded a failure (and was minimizing it). A budget stop must never erase
            // or rename a real finding: keep its identity and replayable input, drop only the trials.
            lock (ConsoleLock)
            {
                Console.WriteLine($"ARTIFACT BUDGET {budget.MaxBytes / (1024 * 1024)} MB reached " +
                    $"({budget.Accounted / (1024 * 1024)} MB accounted); stopped {target.Name} seed={seed} " +
                    "after it recorded a failure; the failure is kept.");
            }
            await FuzzArtifacts.KeepFailureAfterBudgetStopAsync(directory, target.Name, seed, options.Count, started,
                verdict.ToString(), budget.Accounted, budget.MaxBytes, output, error, input, duration.HasValue);
            return new RunResult(target.Name, seed, directory, false, duration.HasValue);
        }
        if (verdict == FuzzBudgetVerdict.Offender)
        {
            // This run's bytes beyond its allowance overflowed the root: keep its metadata, output and
            // replay input, drop the bulk, and fail loudly so the offending target gets fixed.
            await FuzzArtifacts.WriteArtifactBudgetFailureAsync(directory, target.Name, seed, options.Count,
                started, FuzzArtifacts.DirectorySize(directory), budget.Accounted, budget.MaxBytes, budget.RunShare,
                output, error, input, duration.HasValue);
            return new RunResult(target.Name, seed, directory, false, duration.HasValue);
        }
        if (verdict == FuzzBudgetVerdict.Exhausted)
        {
            // Retained evidence filled the root; this run's excess did not cause it. Its partial epoch
            // is not a finding; free its bytes and stop the shard like an epoch that could not start.
            lock (ConsoleLock)
            {
                Console.WriteLine($"ARTIFACT BUDGET {budget.MaxBytes / (1024 * 1024)} MB reached " +
                    $"({budget.Accounted / (1024 * 1024)} MB accounted, {budget.Used / (1024 * 1024)} MB in {budget.Root}); " +
                    $"stopped {target.Name} seed={seed}, which did not cause it.");
            }
            try { Directory.Delete(directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return new RunResult(target.Name, seed, options.ArtifactDirectory, Passed: false, BudgetStopped: true);
        }
        var passed = process.ExitCode == 0 && !hung;
        if (!File.Exists(Path.Combine(directory, "run.json")))
        {
            await FuzzArtifacts.WriteAbnormalTerminationAsync(directory, target.Name, seed, options.Count,
                started, process.ExitCode, hung, output, error, input, durationBound: duration.HasValue);
        }
        return new RunResult(target.Name, seed, directory, passed, duration.HasValue);
    }

    internal static async Task<FuzzTrialResult> RunTrialAsync(string target, int seed, int count,
        bool durationMode, string directory, string input, TimeSpan timeout, string parentHeartbeat)
    {
        Directory.CreateDirectory(directory);
        var result = Path.Combine(directory, "failure-id.txt");
        var timeoutArtifact = Path.Combine(directory, "trial-timeout.json");
        File.Delete(result);
        File.Delete(timeoutArtifact);
        var heartbeat = Path.Combine(directory, "heartbeat.txt");
        var start = CreateStartInfo(false, directory);
        Add("--child", "trial");
        Add("--target", target);
        Add("--seed", seed.ToString(CultureInfo.InvariantCulture));
        Add("--count", count.ToString(CultureInfo.InvariantCulture));
        Add("--run-directory", directory);
        Add("--ledger", result);
        Add("--heartbeat", heartbeat);
        if (input != null) Add("--input", input);
        if (durationMode) start.ArgumentList.Add("--duration-mode");
        using var process = Process.Start(start) ??
            throw new InvalidOperationException($"Could not start minimization trial for {target}.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        var exitTask = process.WaitForExitAsync();
        if (!await WaitForTrialExitAsync(exitTask, timeout, () => Touch(parentHeartbeat)))
        {
            try { process.Kill(entireProcessTree: true); }
            catch { }
            await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(5)));
            await File.WriteAllTextAsync(timeoutArtifact,
                System.Text.Json.JsonSerializer.Serialize(new { target, seed, count, timeoutSeconds = timeout.TotalSeconds },
                    new JsonSerializerOptions { WriteIndented = true }));
            return new FuzzTrialResult(null, true);
        }
        await outputTask;
        await errorTask;
        if (!File.Exists(result)) return new FuzzTrialResult(null, false);
        var identity = File.ReadAllText(result);
        return new FuzzTrialResult(identity.Length == 0 ? null : identity, false);

        void Add(string name, string value)
        {
            start.ArgumentList.Add(name);
            start.ArgumentList.Add(value);
        }

        static void Touch(string path)
        {
            if (path == null) return;
            try { File.WriteAllText(path, $"{DateTimeOffset.UtcNow:O} minimizing"); }
            catch (IOException) { }
        }
    }

    internal static async Task<bool> WaitForTrialExitAsync(Task exitTask, TimeSpan timeout, Action pulse)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        pulse();
        while (!exitTask.IsCompleted)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return false;
            var delay = remaining < TimeSpan.FromMilliseconds(250) ? remaining : TimeSpan.FromMilliseconds(250);
            if (await Task.WhenAny(exitTask, Task.Delay(delay)) == exitTask) return true;
            pulse();
        }
        return true;
    }

    internal static bool ShouldContinueDiscovery(RunResult result) =>
        result.Passed || result.Finding?.AllowsDiscoveryToContinue == true;

    private static ProcessStartInfo CreateStartInfo(bool coverage, string directory)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (coverage)
        {
            start.ArgumentList.Add("tool");
            start.ArgumentList.Add("run");
            start.ArgumentList.Add("dotnet-coverage");
            start.ArgumentList.Add("collect");
            start.ArgumentList.Add("--output");
            start.ArgumentList.Add(Path.Combine(directory, "coverage.xml"));
            start.ArgumentList.Add("--output-format");
            start.ArgumentList.Add("xml");
            start.ArgumentList.Add("--nologo");
            start.ArgumentList.Add("dotnet");
        }
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        return start;
    }

    /// <summary>
    /// The dump a hang gets. Under an artifact budget (discovery runs and their corpus runs) a mini dump: every
    /// thread's managed stack and lock owners in ~10 MB, where a full dump was ~460 MB and alone filled the
    /// 512 MB budget (#3032). Without a budget (a --replay investigation) a full dump, which also keeps the heap
    /// and async state. --hang-dump-type overrides both.
    /// </summary>
    internal static string HangDumpType(FuzzOptions options) =>
        options.HangDumpType ?? (FuzzArtifactBudget.For(options, MaxParallelism) != null ? "Mini" : "Full");

    internal static ProcessStartInfo DumpStartInfo(int processId, string path, string type)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        foreach (var argument in new[] { "tool", "run", "dotnet-dump", "collect", "--process-id",
            processId.ToString(CultureInfo.InvariantCulture), "--type", type, "--output", path })
            start.ArgumentList.Add(argument);
        return start;
    }

    private static async Task TryCaptureDumpAsync(Process process, string path, string type)
    {
        try
        {
            using var dump = Process.Start(DumpStartInfo(process.Id, path, type));
            if (dump == null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await dump.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { try { dump.Kill(true); } catch { } }
        }
        catch { }
    }

    private static string TraceHash(string directory)
    {
        var replay = FuzzArtifacts.ReadReplay(Path.Combine(directory, "replay.json"));
        return replay.TraceHash;
    }
}

internal sealed record FuzzTrialResult(string FailureId, bool TimedOut);
