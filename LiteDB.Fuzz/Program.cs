using LiteDB.Fuzz.Targets;

namespace LiteDB.Fuzz;

internal static class Program
{
    private static readonly IFuzzTarget[] Targets =
    {
        new QueryFuzzer(), new LinqCacheFuzzer(), new TransactionFuzzer(), new TransactionHandleFuzzer(), new WalFuzzer(),
        new PageFuzzer(), new IndexFuzzer(), new SharedProcessFuzzer(), new LegacySharedProcessFuzzer(), new SharedWakeFuzzer(), new BsonFuzzer(),
        new ParserFuzzer(), new MapperFuzzer(), new StorageFuzzer(), new RebuildFuzzer(),
        new VectorFuzzer(), new SortFuzzer(), new ValueFuzzer(), new IntegrityFuzzer(),
        new SnapshotFuzzer(), new ThreadedSnapshotFuzzer(), new ConcurrentFuzzer(),
        new PowerLossFuzzer(), new BoundaryFuzzer(), new ReadOnlyFuzzer(), new SqlDmlFuzzer(),
        new CompatibilityFuzzer(), new RecoveryFuzzer(), new ChaosFuzzer(), new ApiBoundaryFuzzer(),
        new StorageFailureFuzzer(), new OracleSelfTestFuzzer(), new PressureFuzzer(), new MalformedFileFuzzer(),
        new RebuildTransitionFuzzer(), new ConflictFuzzer(), new TransactionGateFuzzer(), new CursorHandoffFuzzer(),
        new ChecksumPageFuzzer(), new ChecksumWalFuzzer(), new ChecksumMigrationFuzzer(), new ChecksumCrashFuzzer(),
        new CompactCodecFuzzer(), new CompactStorageFuzzer(), new CompactCrashFuzzer(), new CompactPowerLossFuzzer(), new MvccRetirementFuzzer(), new MvccCheckpointFuzzer()
    };

    // Oracle self-tests that fail by design: selectable by exact name, never by "all".
    private static readonly IFuzzTarget[] SelfTestTargets =
        { new SelfTests.DeadlineSelfTestFuzzer(), new SelfTests.DeadlineCompletionSelfTestFuzzer(),
          new SelfTests.BudgetFailureSelfTestFuzzer(), new SelfTests.BudgetFillerSelfTestFuzzer(),
          new SelfTests.BudgetHangSelfTestFuzzer(), new SelfTests.BudgetLiveSelfTestFuzzer(),
          new SelfTests.MinimizationSelfTestFuzzer() };

    internal static async Task<int> Main(string[] args)
    {
        FuzzOptions options;
        try { options = FuzzOptions.Parse(args); }
        catch (HelpRequestedException) { PrintHelp(); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error.Message); PrintHelp(); return 2; }

        if (options.Child == "verify-checkpointed") return CheckpointedFileVerifier.Run(options);
        if (options.Child == "shared" || options.Child == "shared-legacy") return SharedProcessFuzzer.RunChild(options);
        if (options.Child == SharedHeldLeaseCheckpoint.ChildName) return SharedHeldLeaseCheckpoint.RunChild(options);
        if (options.Child == "snapshot-writer") return SnapshotWriterProcess.RunChild(options);
        if (options.Child == "snapshot-reader") return SnapshotFuzzer.RunChild(options);
        if (options.List)
        {
            foreach (var target in Targets) Console.WriteLine($"{target.Name,-14} {target.Description}");
            return 0;
        }
        var replaying = options.Replay != null;
        if (replaying)
        {
            try
            {
                options = FuzzOptions.FromReplay(FuzzArtifacts.ReadReplay(options.Replay),
                    options.ArtifactDirectory, options.Replay, options.HangTimeout, options.MinimizationTimeout,
                    options.HangDumpType);
            }
            catch (Exception error) { Console.Error.WriteLine($"Invalid replay file: {error.Message}"); return 2; }
        }

        IFuzzTarget[] selected;
        try { selected = SelectTargets(options.Targets); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 2; }

        if (options.Child == "target")
        {
            if (selected.Length != 1) return 2;
            var result = await RunAsync(selected[0], options, options.WorkerId);
            Console.WriteLine($"{(result.Passed ? "PASS" : "FAIL")} {result.Target} seed={result.Seed} artifacts={result.Directory}");
            return result.Passed ? 0 : 1;
        }
        if (options.Child == "trial")
        {
            using var trial = new FuzzContext(selected[0].Name, options.Seed, options.Count, null,
                options.RunDirectory, options.DurationReplay, options.InputFile, options.HeartbeatFile);
            trial.HangTimeout = options.HangTimeout;
            trial.SkipStackCapture = true;
            // An overdue operation never returns: report its identity for minimization, then exit.
            trial.DeadlineFailureHandler = error => File.WriteAllTextAsync(options.Ledger, error.FailureId);
            string identity = null;
            try { await selected[0].RunAsync(trial); }
            catch (Exception error) { identity = FailureIdentity.Get(error); }
            await File.WriteAllTextAsync(options.Ledger, identity ?? string.Empty);
            return identity == null ? 0 : 1;
        }

        var campaignStarted = DateTimeOffset.UtcNow;
        var requestedRuns = selected.Length * options.Workers;
        var parallel = Math.Min(FuzzProcessRunner.MaxParallelism, requestedRuns);
        if (options.Duration.HasValue)
            Console.WriteLine($"TOTAL BUDGET {options.Duration.Value:c}: {requestedRuns} runs, {parallel} slots; " +
                "the retained corpus replays first, the shards share what is left");
        // Only a campaign that finishes its final corpus merge below marks the corpus complete (the nightly
        // saves its cache on that marker); a stale marker must not survive into this campaign.
        if (!replaying) FuzzArtifacts.ClearCorpusComplete(options.ArtifactDirectory);
        // Read every corpus before any worker starts: passed epochs rewrite the interesting and
        // coverage files as they finish, which these reads would otherwise race.
        var interesting = replaying ? Array.Empty<FuzzCorpusCase>() : FuzzCorpus.LoadInteresting(options.ArtifactDirectory);
        var corpusCases = replaying ? new List<FuzzCorpusCase>() : FuzzCorpus.Load()
            .Concat(interesting)
            .Concat(FuzzCorpus.LoadCoverage(options.ArtifactDirectory))
            .Where(item => selected.Any(target => target.Name == item.Target))
            .ToList();
        // Only retained interesting cases are re-pinned after a declared generation-contract change.
        var stale = corpusCases.Select(item => interesting.Contains(item) ? FuzzCorpusRepin.StaleContract(item) : null).ToList();
        var campaignDeadline = campaignStarted + options.Duration;
        // A replay that gets its slot after the campaign deadline does not start; one already running
        // replays its exact count.
        List<Task<IReadOnlyList<RunResult>>> corpusRuns = null;
        List<Task<IReadOnlyList<RunResult>>> StartCorpusRuns() => corpusRuns = corpusCases.Select(
            (corpusCase, index) => FuzzProcessRunner.RunEpochsAsync(selected.Single(item => item.Name == corpusCase.Target),
                FuzzOptions.FromCorpus(corpusCase, options.ArtifactDirectory, options.MaxArtifactBytes,
                    pinTrace: stale[index] == null), 0,
                campaignDeadline: campaignDeadline)).ToList();
        var corpusResults = Array.Empty<RunResult>();
        TimeSpan? allocatedDuration = null;
        if (options.Duration.HasValue)
        {
            // --duration is the whole campaign's wall-clock budget, and the nightly sizes its job limit by it,
            // so the corpus replay is part of it. Replayed after the shards, outside the budget, it took
            // 24-30+ minutes and pushed the 150-minute nightly past its 180-minute job limit.
            corpusResults = (await Task.WhenAll(StartCorpusRuns())).SelectMany(result => result).ToArray();
            FuzzProcessRunner.KeepOutOfArtifactBudget(options, corpusResults);
            var left = campaignDeadline.Value - DateTimeOffset.UtcNow;
            if (left < TimeSpan.Zero) left = TimeSpan.Zero;
            allocatedDuration = TimeSpan.FromTicks(left.Ticks * parallel / requestedRuns);
            Console.WriteLine($"CORPUS REPLAY {corpusCases.Count} case(s) in {DateTimeOffset.UtcNow - campaignStarted:c}; " +
                $"{left:c} left, {allocatedDuration.Value:c} per target/worker shard");
        }
        var runs = selected.SelectMany(target => Enumerable.Range(0, options.Workers)
            .Select(worker => FuzzProcessRunner.RunEpochsAsync(target, options, worker, allocatedDuration,
                campaignDeadline))).ToList();
        // A count-bound campaign queues its shards first, as before, and replays the corpus after them.
        if (!options.Duration.HasValue) runs.AddRange(StartCorpusRuns());
        var results = (await Task.WhenAll(runs)).SelectMany(result => result).Concat(corpusResults).ToArray();
        // A replay stopped at the campaign deadline did not pass, so it is not re-pinned.
        FuzzCorpusRepin.Apply(options.ArtifactDirectory,
            corpusCases.Select((item, index) => (item, stale[index], corpusRuns[index].Result)));
        // Passed duration epochs were already merged and pruned as they finished.
        var pending = results.Where(result => !result.Compacted).ToArray();
        FuzzArtifacts.MergeInterestingCorpus(pending, options.ArtifactDirectory);
        if (options.CoverageGuided) FuzzArtifacts.MergeCoverageCorpus(pending, options.ArtifactDirectory);
        foreach (var result in pending.Where(item => item.Passed && item.PruneSuccessfulArtifacts))
            FuzzArtifacts.PruneSuccessfulDurationRun(result.Directory);
        if (!replaying) FuzzArtifacts.MarkCorpusComplete(options.ArtifactDirectory, results);
        var failed = results.Count(result => result.BlocksBuild);
        var recorded = results.Count(result => !result.Passed && !result.BlocksBuild);
        Console.WriteLine($"FUZZ SUMMARY: {results.Count(result => result.Passed)} passed, " +
            $"{recorded} known/expected, {failed} blocking failures");
        foreach (var result in results)
            Console.WriteLine($"{ResultLabel(result)} {result.Target} seed={result.Seed} artifacts={result.Directory}");
        return failed == 0 ? 0 : 1;
    }

    private static async Task<RunResult> RunAsync(IFuzzTarget target, FuzzOptions options, int worker)
    {
        var seed = options.Seed;
        var directory = options.RunDirectory ??
            FuzzArtifacts.CreateRunDirectory(options.ArtifactDirectory, target.Name, seed, worker);
        var started = DateTimeOffset.UtcNow;
        Exception failure = null;
        using var context = new FuzzContext(target.Name, seed, options.Count, options.Duration, directory,
            options.DurationReplay, options.InputFile, options.HeartbeatFile);
        context.HangTimeout = options.HangTimeout;
        // The deadline watchdog fails a run whose operation never returns: same artifacts, then exit.
        context.DeadlineFailureHandler = async error =>
        {
            await RecordFailureAsync(target, options, context, started, error);
            FuzzMarkers.Write(context);
            await FuzzArtifacts.WriteResultAsync(context, started, error);
        };
        Console.WriteLine($"START {target.Name} seed={seed} count={options.Count} worker={worker}");
        FuzzMarkers.Reset();
        try
        {
            await Task.Run(() => target.RunAsync(context));
            // Ownership violations latched at mutex releases after the last oracle call.
            context.ThrowLatchedOracleFailures();
            if (options.ExpectedInputHash != null &&
                !string.Equals(options.ExpectedInputHash, context.Input.Hash(), StringComparison.OrdinalIgnoreCase))
            {
                throw new FuzzFailureException("CORPUS_INPUT_CONTRACT_DRIFT",
                    $"Corpus input changed: expected {options.ExpectedInputHash}, actual {context.Input.Hash()}.");
            }
            if (options.ExpectedTraceHash != null &&
                !string.Equals(options.ExpectedTraceHash, context.TraceHash(), StringComparison.OrdinalIgnoreCase))
            {
                throw new FuzzFailureException("CORPUS_TRACE_CONTRACT_DRIFT",
                    $"Corpus trace changed: expected {options.ExpectedTraceHash}, actual {context.TraceHash()}.");
            }
        }
        catch (Exception error)
        {
            failure = error;
            await RecordFailureAsync(target, options, context, started, error);
        }
        FuzzMarkers.Write(context);
        await FuzzArtifacts.WriteResultAsync(context, started, failure);
        return new RunResult(target.Name, seed, directory, failure == null);
    }

    /// <summary>Persist a failure, its markers and recorded input, then minimize it when the run calls for it.</summary>
    private static async Task RecordFailureAsync(IFuzzTarget target, FuzzOptions options, FuzzContext context,
        DateTimeOffset started, Exception error)
    {
        var directory = context.DirectoryPath;
        var seed = context.Seed;
        var failureText = error.ToString();
        Console.Error.WriteLine($"FUZZ FAILURE {target.Name} seed={seed} step={context.Steps}\n{failureText}");
        // The identity first: a budget stop before run.json exists must still record this failure as itself.
        await FuzzArtifacts.WriteFailureIdentityAsync(directory, FailureIdentity.Get(error));
        await File.WriteAllTextAsync(Path.Combine(directory, "failure-before-minimization.txt"), failureText);
        FuzzMarkers.Write(context);
        // Persist the original failure and flush recorded input before minimization replays it.
        await FuzzArtifacts.WriteResultAsync(context, started, error);
        try
        {
            var failureId = FailureIdentity.Get(error);
            var finding = FuzzFindingRegistry.Resolve(target.Name, failureId);
            if (FuzzFindingRegistry.ShouldMinimize(options.Duration.HasValue, finding))
            {
                // A trial that reproduces an overdue operation runs past its deadline first.
                var trialTimeout = failureId.StartsWith("DEADLINE_", StringComparison.Ordinal) &&
                    context.Oracles.LongestDeadline + TimeSpan.FromSeconds(30) > options.MinimizationTimeout
                    ? context.Oracles.LongestDeadline + TimeSpan.FromSeconds(30) : options.MinimizationTimeout;
                context.MinimizedCount = await MinimizeAsync(target, context, failureId,
                    trialTimeout, options.HeartbeatFile);
            }
        }
        catch (Exception minimizationError)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "minimization-error.txt"),
                minimizationError.ToString());
        }
    }

    private static async Task<int?> MinimizeAsync(IFuzzTarget target, FuzzContext failed, string failureId,
        TimeSpan trialTimeout, string parentHeartbeat)
    {
        const int maximumSteps = 100_000;
        var low = 1;
        var high = Math.Min(Math.Max(1, failed.Steps), maximumSteps);
        string reproducing = null;
        if ((await Replay(high)).FailureId != failureId) return null;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if ((await Replay(middle)).FailureId == failureId) high = middle;
            else low = middle + 1;
        }
        return high;

        async Task<FuzzTrialResult> Replay(int count)
        {
            var directory = Path.Combine(failed.DirectoryPath, "minimization", count.ToString());
            var result = await FuzzProcessRunner.RunTrialAsync(target.Name, failed.Seed, count,
                failed.DurationBound, directory, failed.Input.OutputPath, trialTimeout, parentHeartbeat);
            failed.PulseHeartbeat();
            // Keep only the shortest reproducing trial (and the record of a timed-out one): every trial
            // writes its own databases, and a minimizing run must not grow toward the artifact budget (#3032).
            if (result.FailureId == failureId)
            {
                if (reproducing != null) FuzzArtifacts.PruneTrial(reproducing);
                reproducing = directory;
            }
            else FuzzArtifacts.PruneTrial(directory);
            return result;
        }
    }

    private static IFuzzTarget[] SelectTargets(IEnumerable<string> names)
    {
        var requested = names.ToArray();
        if (requested.Any(name => name.Equals("all", StringComparison.OrdinalIgnoreCase))) return Targets;
        return requested.Select(name => Targets.Concat(SelfTestTargets).FirstOrDefault(target => target.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown target '{name}'. Use --list to see target names.")).Distinct().ToArray();
    }

    private static void PrintHelp()
    {
        Console.WriteLine("LiteDB deterministic fuzz runner");
        Console.WriteLine("  --target <name[,name]|all>  target(s) to run (default: all)");
        Console.WriteLine("  --seed <int>                first deterministic seed");
        Console.WriteLine("  --count <int>               cases/operations per target");
        Console.WriteLine("  --duration <hh:mm:ss|Nm>    total wall-clock budget shared across selected runs");
        Console.WriteLine("  --epoch-duration <Nm>       fresh-process epoch bound (default: 30s)");
        Console.WriteLine("  --hang-timeout <Nm>         no-progress watchdog (default: 90s)");
        Console.WriteLine("  --hang-dump-type <type>     Mini, Triage, Heap or Full (default: Mini under an artifact budget, Full without)");
        Console.WriteLine("  --minimization-timeout <Nm> per-prefix minimization bound (default: 30s)");
        Console.WriteLine("  --workers <int>             parallel deterministic seed shards");
        Console.WriteLine("  --artifact-dir <path>       raw traces and summaries");
        Console.WriteLine("  --max-artifact-mb <int>     artifact-root budget; 0 disables (default: 512)");
        Console.WriteLine("  --replay <replay.json>      replay one saved target/seed/count");
        Console.WriteLine("  --coverage-guided           retain seeds that add new LiteDB IL-range coverage");
        Console.WriteLine("  --determinism-check         rerun and compare input/trace hashes");
        Console.WriteLine("  --child verify-checkpointed --database <file>  read-only structural check of a quiescent fixture");
        Console.WriteLine("  --list                      list targets");
    }

    private static string ResultLabel(RunResult result)
    {
        if (result.Passed) return "PASS";
        if (result.BudgetStopped) return "BUDGET";
        return result.Finding == null ? "FAIL" : result.Finding.Status.ToString().ToUpperInvariant();
    }

}

internal sealed record RunResult(string Target, int Seed, string Directory, bool Passed,
    bool PruneSuccessfulArtifacts = false, FuzzFindingResolution Finding = null, bool Compacted = false,
    bool BudgetStopped = false)
{
    internal bool BlocksBuild => !Passed &&
        (!PruneSuccessfulArtifacts || Finding?.AllowsDiscoveryToContinue != true);
}
