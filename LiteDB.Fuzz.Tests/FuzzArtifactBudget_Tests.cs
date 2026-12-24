using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>The artifact budget holds the whole root, active runs included, to one limit (#3032).</summary>
public sealed class FuzzArtifactBudget_Tests
{
    [Fact]
    public void Concurrent_runs_cannot_each_grow_to_the_whole_budget()
    {
        using var root = new ScratchDirectory();
        // Four slots: each active run has a 250-byte scratch allowance.
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.Zero);
        var first = Run(root, "first", budget);
        var second = Run(root, "second", budget);

        // Each run is below the limit on its own (the old per-run check passed both); together their
        // bytes beyond the allowances (650 + 600) exceed it.
        Write(first, 900);
        Write(second, 850);
        Assert.True(FuzzArtifacts.DirectorySize(first) < budget.MaxBytes);
        Assert.True(FuzzArtifacts.DirectorySize(second) < budget.MaxBytes);

        var verdicts = new[] { budget.Poll(first), budget.Poll(second) };

        // Exactly one run is stopped: the larger, whose excess alone overflows the limit.
        Assert.Equal(FuzzBudgetVerdict.Offender, verdicts[0]);
        Assert.Equal(FuzzBudgetVerdict.Continue, verdicts[1]);
        Assert.Equal(1250, budget.Accounted);
        // While that stop is pending, the other run is not stopped for the same bytes.
        Write(second, 100);
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(second));

        // Once the offender is cleaned up and unregistered, the root fits again.
        Directory.Delete(first, true);
        budget.Unregister(first);
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(second));
        Assert.False(budget.Exhausted());
    }

    [Fact]
    public void Scratch_databases_within_the_allowance_do_not_count()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.Zero);
        // Four active runs at their 250-byte allowance plus 900 retained bytes: 1900 bytes on disk.
        Write(Path.Combine(root.Path, "retained"), 900);
        var runs = Enumerable.Range(0, 4).Select(index => Run(root, $"run{index}", budget)).ToArray();
        foreach (var run in runs) Write(run, 250);

        Assert.All(runs, run => Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(run)));
        Assert.Equal(1900, budget.Used);
        Assert.Equal(900, budget.Accounted);
        Assert.False(budget.Exhausted());
    }

    [Fact]
    public void A_run_that_did_not_cause_the_overflow_is_stopped_as_exhaustion_not_as_an_offender()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.Zero);
        // Evidence retained from earlier failures already exceeds the limit.
        Write(Path.Combine(root.Path, "retained"), 1020);
        var small = Run(root, "small", budget);
        var smaller = Run(root, "smaller", budget);
        Write(small, 270);
        Write(smaller, 30);

        // 1040 accounted bytes: the largest run is stopped, but without its 20-byte excess the root would
        // still be over the limit, so it is not blamed with an ARTIFACT_BUDGET finding.
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(smaller));
        Assert.Equal(FuzzBudgetVerdict.Exhausted, budget.Poll(small));
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(smaller));
    }

    [Fact]
    public void The_gate_counts_what_stays_and_leaves_active_runs_to_their_polls()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.Zero);
        var active = Run(root, "active", budget);
        Write(active, 1300);
        // The active run overflows the root alone. Its poll stops it; another shard's epoch may still start.
        Assert.False(budget.Exhausted());
        Assert.Equal(1300, budget.Used);
        Assert.Equal(1050, budget.Accounted);
        Assert.Equal(FuzzBudgetVerdict.Offender, budget.Poll(active));
        Assert.False(budget.Exhausted());

        // Bytes that no run will free close the gate at the limit, whatever the active run holds.
        var retained = Path.Combine(root.Path, "retained");
        Write(retained, 999);
        Assert.False(budget.Exhausted());
        Write(retained, 1);
        Assert.True(budget.Exhausted());

        // A finished run's bytes are retained bytes.
        Directory.Delete(retained, true);
        Assert.False(budget.Exhausted());
        budget.Unregister(active);
        Assert.True(budget.Exhausted());
    }

    [Fact]
    public void A_finished_run_is_judged_although_another_run_waits_to_be_stopped()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.Zero);
        var pending = Run(root, "pending", budget);
        var over = Run(root, "over", budget);
        var small = Run(root, "small", budget);
        Write(pending, 3000);
        Assert.Equal(FuzzBudgetVerdict.Offender, budget.Poll(pending));
        Write(over, 1251);
        Write(small, 1250);

        // Running runs wait until the pending stop has freed its bytes.
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(over));
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(small));

        // Finished ones get their decision now: one byte over the budget by itself, and exactly at it.
        Assert.Equal(FuzzBudgetVerdict.Offender, budget.JudgeFinished(over));
        Assert.Equal(FuzzBudgetVerdict.Offender, budget.JudgeFinished(over));
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.JudgeFinished(small));
    }

    [Fact]
    public void A_finished_run_that_passes_counts_as_retained_for_the_next_judgement()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.Zero);
        var pending = Run(root, "pending", budget);
        var first = Run(root, "first", budget);
        var second = Run(root, "second", budget);
        var innocent = Run(root, "innocent", budget);
        Write(pending, 3000);
        Assert.Equal(FuzzBudgetVerdict.Offender, budget.Poll(pending));
        Write(first, 900);
        Write(second, 900);
        Write(innocent, 250);

        // Alone each of the two fits (650 beyond its allowance), but not both. The first one has passed and its
        // bytes stay, although its runner has not unregistered it yet.
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.JudgeFinished(first));
        Assert.Equal(FuzzBudgetVerdict.Offender, budget.JudgeFinished(second));
        // A run within its allowance is never blamed for the others.
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.JudgeFinished(innocent));
    }

    [Fact]
    public void Unregistered_directories_are_never_stopped()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 100, 1, refresh: TimeSpan.Zero);
        var replay = Path.Combine(root.Path, "corpus-replay");
        Write(replay, 500);
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(replay));
        Assert.True(budget.Exhausted());
    }

    [Fact]
    public void A_corpus_run_is_tracked_but_never_stopped_or_blamed_for_its_own_bytes()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.Zero);
        var corpus = Path.Combine(root.Path, "corpus");
        Directory.CreateDirectory(corpus);
        budget.Register(corpus, exempt: true);
        var shard = Run(root, "shard", budget);
        Write(shard, 400);
        Write(corpus, 1200);

        // 1400 bytes beyond the allowances; without the corpus run's 950 the shard's 150 fit easily. The old
        // runner counted the corpus run as retained bytes and blamed the shard as ARTIFACT_BUDGET_<shard>.
        Assert.False(budget.Exhausted(), "a running corpus case must not budget-stop the shard's next epoch");
        Assert.Equal(1100, budget.Accounted);
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(shard));
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(corpus));

        // A shard whose own excess overflows the limit is still the offender beside a corpus run.
        Write(shard, 1000);
        Assert.Equal(FuzzBudgetVerdict.Offender, budget.Poll(shard));
    }

    [Fact]
    public void The_offender_is_judged_without_corpus_excess()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.Zero);
        Write(Path.Combine(root.Path, "retained"), 800);
        var corpus = Path.Combine(root.Path, "corpus");
        Directory.CreateDirectory(corpus);
        budget.Register(corpus, exempt: true);
        Write(corpus, 1000);
        var shard = Run(root, "shard", budget);
        Write(shard, 600);

        // Without the corpus run's 750-byte excess the root holds 1150; without the shard's own 350-byte
        // excess it would fit (800), so the shard is the offender and keeps its budget-failure replay.
        Assert.Equal(FuzzBudgetVerdict.Offender, budget.Poll(shard));
    }

    [Fact]
    public void A_step_database_deleted_while_measuring_does_not_inflate_the_root()
    {
        // Budget 1000, allowance 250, 900 retained, an active run with a 200-byte step database that the
        // child deletes at its next step. Measuring the root and the run in separate reads could see the
        // file in the first read and not in the second, counting 1100 and stopping the run. Every listing
        // here alternates between "before" and "after" the deletion.
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "budget-" + Guid.NewGuid().ToString("N")));
        var run = Path.Combine(root, "run");
        var listings = 0;
        IEnumerable<(string, long)> Files(string _)
        {
            yield return (Path.Combine(root, "retained.bin"), 900);
            if (listings++ % 2 == 0) yield return (Path.Combine(run, "step.db"), 200);
        }
        var budget = new FuzzArtifactBudget(root, 1000, 4, Files, TimeSpan.Zero);
        budget.Register(run);

        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(run));
            Assert.Equal(900, budget.Accounted);
            Assert.False(budget.Exhausted());
        }
    }

    [Fact]
    public void A_passed_epoch_keeps_its_allowance_until_it_is_compacted()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.Zero);
        Write(Path.Combine(root.Path, "retained"), 900);
        var passed = Run(root, "passed", budget);
        var running = Run(root, "running", budget);
        Write(passed, 200);
        Write(running, 200);

        // The passed epoch's last step database is still there while it is merged and pruned. Unregistering
        // it now would count those 200 bytes in full (1100 accounted) and stop the innocent running epoch.
        budget.Retire(passed);
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(running));
        Assert.Equal(900, budget.Accounted);
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(passed));

        // After pruning, unregistering frees the allowance and the root still fits.
        Directory.Delete(passed, true);
        budget.Unregister(passed);
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(running));
    }

    [Fact]
    public void Retiring_a_run_invalidates_the_cached_measurement()
    {
        using var root = new ScratchDirectory();
        // A refresh interval no poll in this test reaches: only invalidation can make Poll measure again.
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.FromHours(1));
        Write(Path.Combine(root.Path, "retained"), 200);
        var retiring = Run(root, "retiring", budget);
        var running = Run(root, "running", budget);
        Write(retiring, 900);
        Write(running, 1000);
        budget.Exhausted();
        Assert.Equal(1600, budget.Accounted);

        budget.Retire(retiring);

        // Fresh: 1600 accounted, 650 of it the retired run's excess, so 950 fits the limit.
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(running));
    }

    [Fact]
    public void Corpus_runs_share_their_parents_budget_instance()
    {
        using var root = new ScratchDirectory();
        var parent = FuzzOptions.Parse(new[] { "--artifact-dir", root.Path, "--max-artifact-mb", "8" });
        var corpus = FuzzOptions.FromCorpus(new FuzzCorpusCase("value", 1, 1, "test"), root.Path, parent.MaxArtifactBytes);
        Assert.Equal(0, corpus.MaxArtifactBytes);
        Assert.Same(FuzzArtifactBudget.For(parent, 4), FuzzArtifactBudget.For(corpus, 4));
        Assert.Null(FuzzArtifactBudget.For(FuzzOptions.FromCorpus(new FuzzCorpusCase("value", 1, 1, "test"), root.Path), 4));
    }

    [Fact]
    public void Hang_dumps_are_mini_under_a_budget_and_full_for_a_replay()
    {
        using var root = new ScratchDirectory();
        // A full dump (~460 MB on the hosted runner) alone filled the 512 MB budget and stopped the shard.
        var campaign = FuzzOptions.Parse(new[] { "--artifact-dir", root.Path });
        Assert.Equal("Mini", FuzzProcessRunner.HangDumpType(campaign));
        var corpus = FuzzOptions.FromCorpus(new FuzzCorpusCase("value", 1, 1, "test"), root.Path, campaign.MaxArtifactBytes);
        Assert.Equal("Mini", FuzzProcessRunner.HangDumpType(corpus));
        // A replay has no budget: the dump keeps the heap and async state.
        var replay = FuzzOptions.FromReplay(new FuzzReplay("value", 1, 1), root.Path, Path.Combine(root.Path, "replay.json"),
            TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30));
        Assert.Equal("Full", FuzzProcessRunner.HangDumpType(replay));
        // A deliberate investigation chooses explicitly.
        Assert.Equal("Full", FuzzProcessRunner.HangDumpType(FuzzOptions.Parse(new[]
            { "--artifact-dir", root.Path, "--hang-dump-type", "full" })));
        Assert.Equal("Heap", FuzzProcessRunner.HangDumpType(FuzzOptions.FromReplay(new FuzzReplay("value", 1, 1), root.Path,
            Path.Combine(root.Path, "replay.json"), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30), "Heap")));
        Assert.Throws<ArgumentException>(() => FuzzOptions.Parse(new[] { "--hang-dump-type", "everything" }));

        var arguments = FuzzProcessRunner.DumpStartInfo(1234, "hang.dmp", "Mini").ArgumentList.ToArray();
        Assert.Equal(new[] { "tool", "run", "dotnet-dump", "collect" }, arguments[..4]);
        Assert.Equal("Mini", arguments[Array.IndexOf(arguments, "--type") + 1]);
        Assert.Equal("1234", arguments[Array.IndexOf(arguments, "--process-id") + 1]);
    }

    private static string Run(ScratchDirectory root, string name, FuzzArtifactBudget budget)
    {
        var path = Path.Combine(root.Path, name);
        Directory.CreateDirectory(path);
        budget.Register(path);
        return path;
    }

    private static void Write(string directory, int bytes)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, Guid.NewGuid().ToString("N")), new byte[bytes]);
    }
}
