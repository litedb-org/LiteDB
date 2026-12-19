using System.Diagnostics;
using System.Text.Json;
using LiteDB.Fuzz.SelfTests;
using LiteDB.Fuzz.Targets;
using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>
/// <c>--duration</c> is the whole campaign's wall-clock budget. The nightly sizes its job limit by it, and the
/// retained-corpus replay used to run after the shards had spent the budget (24-30+ minutes on the nightly),
/// which cancelled both nightly shards at their 180-minute job limit.
/// Its campaigns and capped shards wait for the static process slots, so no other test may hold them meanwhile.
/// </summary>
[Collection(CampaignBudgetCollection.Name)]
public sealed class CampaignBudget_Tests
{
    [Fact]
    public async Task A_duration_campaign_replays_its_retained_corpus_first_and_inside_the_budget()
    {
        using var root = new ScratchDirectory();
        // Two count-bound seed replays carried over in the retained coverage corpus.
        File.WriteAllLines(Path.Combine(root.Path, "coverage-corpus.jsonl"), new[] { 11, 12 }.Select(seed =>
            System.Text.Json.JsonSerializer.Serialize(new FuzzCorpusCase("value", seed, 200, "retained by an earlier campaign"))));

        var clock = Stopwatch.StartNew();
        Assert.Equal(0, await Program.Main(new[]
        {
            "--target", "value", "--seed", "5", "--duration", "12s", "--epoch-duration", "4s",
            "--max-artifact-mb", "0", "--artifact-dir", root.Path
        }));
        clock.Stop();

        var runs = Directory.EnumerateFiles(root.Path, "run.json", SearchOption.AllDirectories)
            .Select(path => JsonDocument.Parse(File.ReadAllText(path)).RootElement)
            .Select(run => (Seed: run.GetProperty("seed").GetInt32(),
                Started: run.GetProperty("startedUtc").GetDateTimeOffset(),
                Finished: run.GetProperty("finishedUtc").GetDateTimeOffset()))
            .ToList();
        var corpus = runs.Where(run => run.Seed is 11 or 12).ToList();
        var shard = runs.Except(corpus).ToList();
        Assert.Equal(2, corpus.Count);
        Assert.NotEmpty(shard);
        // The corpus is replayed before the shard's epochs, so the shard gets only what the replay left.
        Assert.True(shard.Min(run => run.Started) >= corpus.Max(run => run.Finished),
            "a shard epoch started before the retained corpus finished replaying");
        // Only the last epoch's process exit may run past the budget, never a whole corpus replay.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12 + 20), $"campaign took {clock.Elapsed}");
    }

    [Fact]
    public async Task Bytes_the_corpus_replay_left_do_not_budget_stop_the_shards_that_follow_it()
    {
        using var root = new ScratchDirectory();
        // An even-seed filler keeps 30 x 256 KiB: several times the whole budget of 1 MiB per process slot.
        File.WriteAllText(Path.Combine(root.Path, "coverage-corpus.jsonl"), System.Text.Json.JsonSerializer.Serialize(
            new FuzzCorpusCase(BudgetFillerSelfTestFuzzer.TargetName, 2, 30, "retained by an earlier campaign")) +
            Environment.NewLine);

        // The shard (odd seed 3, one epoch) stays inside its scratch allowance.
        Assert.Equal(0, await Program.Main(new[]
        {
            "--target", BudgetFillerSelfTestFuzzer.TargetName, "--seed", "3", "--duration", "12s",
            "--epoch-duration", "60s", "--max-artifact-mb", FuzzProcessRunner.MaxParallelism.ToString(),
            "--artifact-dir", root.Path
        }));
        Assert.True(File.Exists(Path.Combine(root.Path, FuzzArtifacts.CorpusCompleteFile)),
            "a budget-stopped shard would leave the corpus incomplete");
        Assert.Contains(Directory.EnumerateFiles(root.Path, "run.json", SearchOption.AllDirectories),
            path => JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("seed").GetInt32() == 3);
    }

    [Fact]
    public async Task A_shard_ends_with_the_campaign_and_a_shard_left_no_time_does_not_pass()
    {
        using var root = new ScratchDirectory();
        var options = FuzzOptions.Parse(new[]
        {
            "--target", "value", "--seed", "7", "--duration", "60s", "--epoch-duration", "2s",
            "--max-artifact-mb", "0", "--artifact-dir", root.Path
        });

        // Its own allocation would run a minute; the campaign deadline stops it after about three seconds.
        var clock = Stopwatch.StartNew();
        var capped = await FuzzProcessRunner.RunEpochsAsync(new ValueFuzzer(), options, 0,
            TimeSpan.FromSeconds(60), DateTimeOffset.UtcNow.AddSeconds(3));
        clock.Stop();
        Assert.NotEmpty(capped);
        Assert.All(capped, result => Assert.True(result.Passed, $"{result.Directory} did not pass"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3 + 20), $"capped shard took {clock.Elapsed}");

        // A shard whose campaign has no time left never ran: it is reported, not counted as a pass.
        var starved = Assert.Single(await FuzzProcessRunner.RunEpochsAsync(new ValueFuzzer(), options, 1,
            TimeSpan.FromSeconds(60), DateTimeOffset.UtcNow));
        Assert.False(starved.Passed);
        Assert.True(starved.BudgetStopped);
        Assert.True(starved.BlocksBuild);
    }

    [Fact]
    public async Task A_count_bound_campaign_queues_its_shards_before_the_corpus_replay()
    {
        using var root = new ScratchDirectory();
        // One retained replay per process slot (about three seconds each): replayed first, they would hold
        // every slot and the shard would start only after one of them finished.
        var corpusSeeds = Enumerable.Range(0, FuzzProcessRunner.MaxParallelism).Select(index => 101 + 2 * index).ToArray();
        WriteCoverageCorpus(root.Path, corpusSeeds.Select(seed => new FuzzCorpusCase(
            BudgetFillerSelfTestFuzzer.TargetName, seed, 60, "retained by an earlier campaign")));

        Assert.Equal(0, await Program.Main(new[]
        {
            "--target", BudgetFillerSelfTestFuzzer.TargetName, "--seed", "3", "--count", "4",
            "--max-artifact-mb", "0", "--artifact-dir", root.Path
        }));

        var runs = ReadRuns(root.Path);
        var corpus = runs.Where(run => corpusSeeds.Contains(run.Seed)).ToList();
        var shard = Assert.Single(runs, run => run.Seed == 3);
        Assert.Equal(corpusSeeds.Length, corpus.Count);
        Assert.All(corpus, run => Assert.Equal(60, run.Steps));
        Assert.True(shard.Started < corpus.Min(run => run.Finished),
            "the count-bound shard waited behind the corpus replay");
    }

    [Fact]
    public async Task A_corpus_replay_queued_past_the_campaign_deadline_does_not_start()
    {
        using var root = new ScratchDirectory();
        // Two more retained replays (about five seconds each) than process slots: the first batch fills
        // every slot, and the rest get theirs only after the 2-second budget is spent.
        var corpusSeeds = Enumerable.Range(0, FuzzProcessRunner.MaxParallelism + 2).Select(index => 101 + 2 * index).ToArray();
        WriteCoverageCorpus(root.Path, corpusSeeds.Select(seed => new FuzzCorpusCase(
            BudgetFillerSelfTestFuzzer.TargetName, seed, 100, "retained by an earlier campaign")));

        var clock = Stopwatch.StartNew();
        // Cases that never replayed leave the campaign failed, like a shard left no time.
        Assert.Equal(1, await Program.Main(new[]
        {
            "--target", BudgetFillerSelfTestFuzzer.TargetName, "--seed", "3", "--duration", "2s",
            "--max-artifact-mb", "0", "--artifact-dir", root.Path
        }));
        clock.Stop();

        var runs = ReadRuns(root.Path);
        // Only the first batch started, and each of those replayed its exact count.
        var corpus = runs.Where(run => corpusSeeds.Contains(run.Seed)).ToList();
        Assert.Equal(FuzzProcessRunner.MaxParallelism, corpus.Count);
        Assert.All(corpus, run => Assert.Equal(100, run.Steps));
        Assert.DoesNotContain(runs, run => run.Seed == 3);
        Assert.False(File.Exists(Path.Combine(root.Path, FuzzArtifacts.CorpusCompleteFile)),
            "a campaign that left corpus cases unreplayed marked its corpus complete");
        // One batch of about five seconds, never a second one.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5 + 4), $"campaign took {clock.Elapsed}");
    }

    private static void WriteCoverageCorpus(string root, IEnumerable<FuzzCorpusCase> cases) =>
        File.WriteAllLines(Path.Combine(root, "coverage-corpus.jsonl"),
            cases.Select(item => System.Text.Json.JsonSerializer.Serialize(item)));

    private static List<(int Seed, long Steps, DateTimeOffset Started, DateTimeOffset Finished)> ReadRuns(string root) =>
        Directory.EnumerateFiles(root, "run.json", SearchOption.AllDirectories)
            .Select(path => JsonDocument.Parse(File.ReadAllText(path)).RootElement)
            .Select(run => (run.GetProperty("seed").GetInt32(), run.GetProperty("steps").GetInt64(),
                run.GetProperty("startedUtc").GetDateTimeOffset(), run.GetProperty("finishedUtc").GetDateTimeOffset()))
            .ToList();
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CampaignBudgetCollection
{
    public const string Name = "Campaign budget";
}
