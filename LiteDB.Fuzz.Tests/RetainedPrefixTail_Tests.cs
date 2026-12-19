using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>
/// A retained interesting case stores the recorded input up to the start of the step after its last
/// one. A target that draws after its step loop (the vector target validates once more after
/// <c>Rebuild</c>) ran past that prefix, and every such case failed its nightly replay with
/// "Recorded fuzz input was exhausted" (#3172). Once the loop has ended, replay continues the
/// recorded chain; running out inside a step still fails.
/// </summary>
public sealed class RetainedPrefixTail_Tests
{
    private const string Target = "tail-probe";
    private const int Seed = 3172;
    private const int Steps = 5;
    private const int NoveltyStep = 2;

    [Fact]
    public async Task A_retained_prefix_replays_draws_made_after_the_step_loop()
    {
        using var root = new ScratchDirectory();
        var (retained, recorded) = await RecordAndRetain(root.Path);
        Assert.Equal(NoveltyStep, retained.Count);

        using var replay = new FuzzContext(Target, Seed, retained.Count, null, Path.Combine(root.Path, "replay"),
            inputPath: Path.Combine(root.Path, retained.InputFile));
        var words = Run(replay);

        // Every word of the retained steps comes from the recording; the draws after the loop continue
        // its chain, which for a generated recording is what the original run drew next.
        Assert.Equal(recorded.Take(words.Count), words);
        Assert.Equal((ulong)PostLoopDraws, replay.Input.TailWords);
        Assert.Equal(retained.InputHash, replay.Input.Hash());
    }

    [Fact]
    public async Task A_run_that_fails_after_drawing_the_tail_records_its_tail_words()
    {
        using var root = new ScratchDirectory();
        var (retained, _) = await RecordAndRetain(root.Path);
        var directory = Path.Combine(root.Path, "replay");
        using (var replay = new FuzzContext(Target, Seed, retained.Count, null, directory,
            inputPath: Path.Combine(root.Path, retained.InputFile)))
        {
            Run(replay);
            // As when the final validation fails after its draws: the failure result carries the count.
            await FuzzArtifacts.WriteResultAsync(replay, DateTimeOffset.UtcNow, new InvalidOperationException("final check"));
        }
        using var result = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "run.json")));
        Assert.Equal("failed", result.RootElement.GetProperty("status").GetString());
        Assert.Equal(PostLoopDraws, result.RootElement.GetProperty("metrics").GetProperty("inputTailWords").GetInt32());
    }

    [Fact]
    public async Task A_prefix_that_runs_out_inside_a_step_still_fails()
    {
        using var root = new ScratchDirectory();
        var (retained, _) = await RecordAndRetain(root.Path);

        // One more step than the prefix holds: its draws are inside the loop, a changed input contract.
        using var replay = new FuzzContext(Target, Seed, retained.Count + 1, null, Path.Combine(root.Path, "replay"),
            inputPath: Path.Combine(root.Path, retained.InputFile));
        var error = Assert.Throws<InvalidDataException>(() => Run(replay));
        Assert.Contains("exhausted", error.Message);
        Assert.Equal(0ul, replay.Input.TailWords);
    }

    [Fact]
    public async Task Replaying_the_same_prefix_twice_draws_the_same_tail()
    {
        using var root = new ScratchDirectory();
        var (retained, _) = await RecordAndRetain(root.Path);
        List<int> Replay(string name)
        {
            using var replay = new FuzzContext(Target, Seed, retained.Count, null, Path.Combine(root.Path, name),
                inputPath: Path.Combine(root.Path, retained.InputFile));
            return Run(replay);
        }

        Assert.Equal(Replay("first"), Replay("second"));
    }

    private const int DrawsPerStep = 3;
    private const int PostLoopDraws = 4;

    // The shape of the vector target: draws in every step, then a final validation that draws again.
    private static List<int> Run(FuzzContext context)
    {
        var words = new List<int>();
        while (context.Next())
        {
            for (var i = 0; i < DrawsPerStep; i++) words.Add(context.Random.Next());
            context.Trace("step", context.Steps);
            if (context.Steps == NoveltyStep) context.ObserveNovelty("tail", context.Steps);
        }
        for (var i = 0; i < PostLoopDraws; i++) words.Add(context.Random.Next());
        return words;
    }

    private static async Task<(FuzzCorpusCase Retained, List<int> Words)> RecordAndRetain(string root)
    {
        var run = Path.Combine(root, "run");
        List<int> words;
        using (var context = new FuzzContext(Target, Seed, Steps, null, run))
        {
            words = Run(context);
            await FuzzArtifacts.WriteResultAsync(context, DateTimeOffset.UtcNow, null);
        }
        FuzzArtifacts.MergeInterestingCorpus(new[] { new RunResult(Target, Seed, run, true) }, root);
        return (Assert.Single(FuzzCorpus.LoadInteresting(root)), words);
    }
}
