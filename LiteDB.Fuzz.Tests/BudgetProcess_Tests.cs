using System.Text.Json;
using LiteDB.Fuzz.SelfTests;
using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>The shared artifact budget driven with real child processes (#3032 review D1 and missing test).</summary>
public sealed class BudgetProcess_Tests
{
    // One MiB of scratch allowance per process slot, whatever the machine's slot count.
    private static readonly int BudgetMb = FuzzProcessRunner.MaxParallelism;

    [Fact]
    public async Task A_budget_stop_during_minimization_keeps_the_recorded_failure_replayable()
    {
        using var root = new ScratchDirectory();
        var options = FuzzOptions.Parse(new[]
        {
            "--artifact-dir", root.Path, "--max-artifact-mb", BudgetMb.ToString(), "--seed", "3032",
            "--duration", "90s", "--epoch-duration", "90s"
        });
        var target = new BudgetFailureSelfTestFuzzer();
        var shard = FuzzProcessRunner.RunEpochsAsync(target, options, 0, TimeSpan.FromSeconds(90));

        // Once the child has recorded its failure and started minimizing it, retained evidence elsewhere
        // fills the root, so the budget stops the minimizing run.
        string recordedId = null;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (recordedId == null && !shard.IsCompleted && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            recordedId = Directory.EnumerateDirectories(root.Path)
                .Where(path => Directory.Exists(Path.Combine(path, "minimization")))
                .Select(FuzzArtifacts.RecordedFailureId).FirstOrDefault(id => !string.IsNullOrEmpty(id));
        }
        Assert.False(string.IsNullOrEmpty(recordedId), "the child never recorded a failure and began minimizing");
        File.WriteAllBytes(Path.Combine(root.Path, "retained.bin"), new byte[2 * BudgetMb * 1024 * 1024]);

        var result = Assert.Single(await shard);

        Assert.False(result.Passed);
        Assert.False(result.BudgetStopped, "a recorded failure must not become a plain budget stop");
        Assert.Equal(recordedId, result.Finding.FailureId);
        Assert.StartsWith("BUDGET_FAILURE_SELFTEST_", recordedId);
        Assert.True(File.Exists(Path.Combine(result.Directory, "budget-stop.json")),
            "the budget did not stop the run during minimization; the scenario was not exercised");
        Assert.False(Directory.Exists(Path.Combine(result.Directory, "minimization")));
        int recordedSteps;
        string recordedTrace;
        using (var run = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Directory, "run.json"))))
        {
            Assert.Equal(recordedId, run.RootElement.GetProperty("failureId").GetString());
            recordedSteps = run.RootElement.GetProperty("steps").GetInt32();
            recordedTrace = run.RootElement.GetProperty("traceHash").GetString();
        }
        Assert.True(recordedSteps >= BudgetFailureSelfTestFuzzer.FailingStep);

        // The kept artifact still replays to the same failure, from its recorded input.
        File.Delete(Path.Combine(root.Path, "retained.bin"));
        var replayPath = Path.Combine(result.Directory, "replay.json");
        var replay = FuzzArtifacts.ReadReplay(replayPath);
        Assert.Equal(recordedId, replay.FailureId);
        var replayOptions = FuzzOptions.FromReplay(replay, Path.Combine(root.Path, "replays"), replayPath,
            TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30));
        Assert.NotNull(replayOptions.InputFile);
        Assert.True(File.Exists(replayOptions.InputFile), replayOptions.InputFile);
        // A different seed: only the recorded input can reach the same, input-dependent failing step.
        using var replayed = new FuzzContext(target.Name, replayOptions.Seed + 1, replayOptions.Count, null,
            Path.Combine(root.Path, "replayed"), replayOptions.DurationReplay, replayOptions.InputFile);
        var again = await Assert.ThrowsAsync<FuzzFailureException>(() => target.RunAsync(replayed));
        Assert.Equal(recordedId, again.FailureId);
        Assert.Equal(recordedSteps, replayed.Steps);
        Assert.Equal(replay.InputHash, replayed.Input.Hash());
        Assert.Equal(recordedTrace, replayed.TraceHash());
    }

    [Fact]
    public async Task Concurrent_child_processes_share_one_budget_and_only_the_offender_is_blamed()
    {
        using var root = new ScratchDirectory();
        // Seed 2: worker 0 (even seed) grows without bound, worker 1 (odd seed) stays within its allowance.
        var options = FuzzOptions.Parse(new[]
        {
            "--artifact-dir", root.Path, "--max-artifact-mb", BudgetMb.ToString(), "--seed", "2",
            "--duration", "20s", "--epoch-duration", "10s", "--workers", "2"
        });
        // The offender is bound by steps, 25 MiB in all, not by time: on a stalled machine a 10-second epoch could
        // end before it had written enough, or before a poll saw it, and pass. A count-bound run always writes
        // everything, and is judged once more after it exits.
        var unbounded = FuzzOptions.Parse(new[]
        {
            "--artifact-dir", root.Path, "--max-artifact-mb", BudgetMb.ToString(), "--seed", "2", "--count", "100"
        });
        var target = new BudgetFillerSelfTestFuzzer();

        var shards = await Task.WhenAll(
            FuzzProcessRunner.RunEpochsAsync(target, unbounded, 0),
            FuzzProcessRunner.RunEpochsAsync(target, options, 1, TimeSpan.FromSeconds(10)));

        var offender = Assert.Single(shards[0]);
        Assert.False(offender.Passed);
        Assert.False(offender.BudgetStopped);
        Assert.Equal("ARTIFACT_BUDGET_BUDGET-FILLER-SELFTEST", FuzzFindingRegistry.Classify(offender).Finding.FailureId);
        Assert.Contains("scratch allowance", File.ReadAllText(Path.Combine(offender.Directory, "stdout.txt")));
        Assert.NotEmpty(shards[1]);
        Assert.All(shards[1], result => Assert.True(result.Passed, $"{result.Directory} did not pass"));
        // Everything retained afterwards fits the budget.
        Assert.True(FuzzArtifacts.DirectorySize(root.Path) <= BudgetMb * 1024L * 1024,
            $"{FuzzArtifacts.DirectorySize(root.Path)} bytes retained");
    }

    [Fact]
    public async Task An_epoch_starts_while_another_run_is_over_its_allowance()
    {
        using var root = new ScratchDirectory();
        var options = FuzzOptions.Parse(new[]
        {
            "--artifact-dir", root.Path, "--max-artifact-mb", BudgetMb.ToString(), "--seed", "2",
            "--duration", "3s", "--epoch-duration", "3s", "--workers", "2"
        });
        // Worker 0 has overflowed the root, and its next poll has not stopped it yet. Worker 1, which waited for
        // a process slot until now, reaches its first pre-epoch gate in exactly that moment.
        var offender = Path.Combine(root.Path, "offender");
        Directory.CreateDirectory(offender);
        File.WriteAllBytes(Path.Combine(offender, "filler.db"), new byte[2 * BudgetMb * 1024 * 1024]);
        var budget = FuzzArtifactBudget.For(options, FuzzProcessRunner.MaxParallelism);
        budget.Register(offender);

        var results = await FuzzProcessRunner.RunEpochsAsync(
            new BudgetFillerSelfTestFuzzer(), options, 1, TimeSpan.FromSeconds(3));

        Assert.NotEmpty(results);
        Assert.All(results, result => Assert.True(result.Passed, $"{result} did not pass"));
        Assert.Equal(FuzzBudgetVerdict.Offender, budget.Poll(offender));
    }

    [Theory]
    [InlineData(2, false)] // even seed: 30 x 256 KiB, over the budget by itself
    [InlineData(3, true)]  // odd seed: stays within its allowance
    public async Task A_run_that_ends_while_another_run_waits_to_be_stopped_is_still_judged(int seed, bool passes)
    {
        using var root = new ScratchDirectory();
        var options = FuzzOptions.Parse(new[]
        {
            "--artifact-dir", root.Path, "--max-artifact-mb", BudgetMb.ToString(), "--seed", seed.ToString(), "--count", "30"
        });
        // Another run was judged to be the offender and has not collected its verdict yet. Until it does, no poll
        // stops anybody else, so only the judgement after the exit can catch this run.
        var pending = Path.Combine(root.Path, "pending");
        Directory.CreateDirectory(pending);
        File.WriteAllBytes(Path.Combine(pending, "filler.db"), new byte[2 * BudgetMb * 1024 * 1024]);
        var budget = FuzzArtifactBudget.For(options, FuzzProcessRunner.MaxParallelism);
        budget.Register(pending);
        Assert.Equal(FuzzBudgetVerdict.Offender, budget.Poll(pending));

        var result = Assert.Single(await FuzzProcessRunner.RunEpochsAsync(new BudgetFillerSelfTestFuzzer(), options, 0));

        Assert.Equal(passes, result.Passed);
        Assert.False(result.BudgetStopped);
        Assert.Equal(passes ? null : "ARTIFACT_BUDGET_BUDGET-FILLER-SELFTEST", FuzzArtifacts.RecordedFailureId(result.Directory));
        Assert.Equal(passes, File.Exists(Path.Combine(result.Directory, "filler.db")));
    }

    [Fact]
    public async Task A_run_over_the_budget_is_stopped_while_it_is_still_writing()
    {
        using var root = new ScratchDirectory();
        var options = FuzzOptions.Parse(new[]
        {
            "--artifact-dir", root.Path, "--max-artifact-mb", BudgetMb.ToString(), "--seed", "2",
            "--duration", "60s", "--epoch-duration", "60s"
        });

        // The child stays alive over the budget until the runner stops it. If nobody does, it leaves a file behind
        // before it exits, so a judgement after an ordinary exit cannot satisfy this test.
        var results = await FuzzProcessRunner.RunEpochsAsync(
            new BudgetLiveSelfTestFuzzer(), options, 0, TimeSpan.FromSeconds(60));

        Assert.False(Directory.EnumerateFiles(root.Path, BudgetLiveSelfTestFuzzer.NotStoppedFile, SearchOption.AllDirectories)
            .Any(), "the runner did not stop a live run over the budget");
        var result = Assert.Single(results);
        Assert.False(result.Passed);
        Assert.False(result.BudgetStopped);
        Assert.Equal("ARTIFACT_BUDGET_BUDGET-LIVE-SELFTEST", result.Finding.FailureId);
        Assert.False(File.Exists(Path.Combine(result.Directory, "filler.db")), "the bulk file was kept");
    }

    [Fact]
    public async Task A_child_that_exits_before_the_first_poll_is_still_judged()
    {
        using var root = new ScratchDirectory();
        // A count-bound filler (even seed: unbounded) writes 30 x 256 KiB within about 1.5 s, before the
        // runner's first 2-second poll, and keeps it all: 6.5 MiB beyond its 1 MiB allowance.
        var options = FuzzOptions.Parse(new[]
        {
            "--artifact-dir", root.Path, "--max-artifact-mb", BudgetMb.ToString(), "--seed", "2", "--count", "30"
        });

        var result = Assert.Single(await FuzzProcessRunner.RunEpochsAsync(new BudgetFillerSelfTestFuzzer(), options, 0));

        Assert.False(result.Passed, "a run that exited over the budget passed");
        Assert.Equal("ARTIFACT_BUDGET_BUDGET-FILLER-SELFTEST", FuzzArtifacts.RecordedFailureId(result.Directory));
    }

    [Fact]
    public async Task A_hanging_run_under_budget_pressure_is_captured_as_a_hang()
    {
        using var root = new ScratchDirectory();
        var options = FuzzOptions.Parse(new[]
        {
            "--artifact-dir", root.Path, "--max-artifact-mb", BudgetMb.ToString(), "--seed", "1", "--count", "5",
            "--hang-timeout", "10s"
        });
        var shard = FuzzProcessRunner.RunEpochsAsync(new BudgetHangSelfTestFuzzer(), options, 0);

        // Once the run has been silent for more than half the hang timeout, the root overflows.
        var deadline = DateTime.UtcNow.AddSeconds(60);
        string heartbeat = null;
        while (!shard.IsCompleted && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            heartbeat ??= Directory.EnumerateFiles(root.Path, "heartbeat.txt", SearchOption.AllDirectories).FirstOrDefault();
            if (heartbeat != null && DateTime.UtcNow - File.GetLastWriteTimeUtc(heartbeat) > TimeSpan.FromSeconds(5.5)) break;
        }
        Assert.NotNull(heartbeat);
        File.WriteAllBytes(Path.Combine(root.Path, "retained.bin"), new byte[2 * BudgetMb * 1024 * 1024]);

        var result = Assert.Single(await shard);

        Assert.False(result.BudgetStopped, "a hang must not become a plain budget stop");
        Assert.Equal("HANG_BUDGET-HANG-SELFTEST", FuzzArtifacts.RecordedFailureId(result.Directory));
    }

    [Fact]
    public async Task Minimization_keeps_only_the_shortest_reproducing_trial()
    {
        using var root = new ScratchDirectory();
        var options = FuzzOptions.Parse(new[]
        {
            "--artifact-dir", root.Path, "--max-artifact-mb", "0", "--seed", "4", "--count", "20"
        });

        var result = Assert.Single(await FuzzProcessRunner.RunEpochsAsync(new MinimizationSelfTestFuzzer(), options, 0));

        Assert.False(result.Passed);
        var minimized = FuzzArtifacts.ReadReplay(Path.Combine(result.Directory, "minimized-replay.json"));
        Assert.Equal(MinimizationSelfTestFuzzer.ShortestFailingCount, minimized.Count);
        var trials = Directory.GetDirectories(Path.Combine(result.Directory, "minimization"));
        // Binary search over 20 steps reproduces at 20, 10, 5 and 3 (and not below 3): several reproducing trials.
        Assert.True(trials.Length >= 4, string.Join(", ", trials.Select(Path.GetFileName)));
        var withFiles = trials.Where(trial => Directory.EnumerateFiles(trial, "*", SearchOption.AllDirectories).Any())
            .Select(Path.GetFileName).ToArray();
        Assert.Equal(new[] { MinimizationSelfTestFuzzer.ShortestFailingCount.ToString() }, withFiles);
    }

    [Fact]
    public async Task A_budget_stop_during_minimization_keeps_the_failure_while_other_workers_share_the_budget()
    {
        using var root = new ScratchDirectory();
        var failing = FuzzOptions.Parse(new[]
        {
            "--artifact-dir", root.Path, "--max-artifact-mb", BudgetMb.ToString(), "--seed", "3032",
            "--duration", "90s", "--epoch-duration", "90s"
        });
        // Odd seeds: two fillers that stay within their allowance and poll the same budget every 2 s.
        var filling = FuzzOptions.Parse(new[]
        {
            "--artifact-dir", root.Path, "--max-artifact-mb", BudgetMb.ToString(), "--seed", "2",
            "--duration", "60s", "--epoch-duration", "60s", "--workers", "4"
        });
        var failure = FuzzProcessRunner.RunEpochsAsync(new BudgetFailureSelfTestFuzzer(), failing, 0, TimeSpan.FromSeconds(90));
        var fillers = new[] { 1, 3 }.Select(worker =>
            FuzzProcessRunner.RunEpochsAsync(new BudgetFillerSelfTestFuzzer(), filling, worker, TimeSpan.FromSeconds(30))).ToArray();

        string recordedId = null;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (recordedId == null && !failure.IsCompleted && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            recordedId = Directory.EnumerateDirectories(root.Path)
                .Where(path => Directory.Exists(Path.Combine(path, "minimization")))
                .Select(FuzzArtifacts.RecordedFailureId).FirstOrDefault(id => !string.IsNullOrEmpty(id));
        }
        Assert.False(string.IsNullOrEmpty(recordedId), "the child never recorded a failure and began minimizing");
        File.WriteAllBytes(Path.Combine(root.Path, "retained.bin"), new byte[2 * BudgetMb * 1024 * 1024]);

        var result = Assert.Single(await failure);
        var others = (await Task.WhenAll(fillers)).SelectMany(item => item).ToArray();

        Assert.False(result.BudgetStopped, "a recorded failure must not become a plain budget stop");
        Assert.Equal(recordedId, result.Finding.FailureId);
        Assert.True(File.Exists(Path.Combine(result.Directory, "budget-stop.json")));
        Assert.Equal(recordedId, FuzzArtifacts.ReadReplay(Path.Combine(result.Directory, "replay.json")).FailureId);
        // The fillers stayed within their allowance: they pass or stop with the budget, but are never blamed.
        Assert.All(others, item => Assert.True(item.Passed || item.BudgetStopped, item.Directory));
    }
}
