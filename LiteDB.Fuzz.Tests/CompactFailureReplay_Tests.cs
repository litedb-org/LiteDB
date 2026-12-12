using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>
/// Negative control for #3032: a deliberately failing target whose failure depends on bulk random bytes
/// leaves a compact input.bin, and replaying the written replay.json reproduces the same failure at the
/// same step with the same trace.
/// </summary>
public sealed class CompactFailureReplay_Tests
{
    private const string Target = "bulk-negative-control";

    [Fact]
    public async Task A_compactly_recorded_failure_replays_to_the_same_failure()
    {
        using var root = new ScratchDirectory();
        var run = Path.Combine(root.Path, "run");
        int failedAt;
        string failureId;
        using (var context = new FuzzContext(Target, 3032, 100_000, null, run))
        {
            var error = await Assert.ThrowsAsync<FuzzFailureException>(() => FailOnBulkBytes(context));
            failedAt = context.Steps;
            failureId = error.FailureId;
            await FuzzArtifacts.WriteResultAsync(context, DateTimeOffset.UtcNow, error);
        }

        // The failure is many steps deep, so a decoding error would move or lose it.
        Assert.True(failedAt > 10, $"failed at step {failedAt}");
        var input = Path.Combine(run, "input.bin");
        Assert.True(FuzzInputFormat.LogicalLength(input) > 64L * 1024 * failedAt);
        Assert.Equal(FuzzInputFormat.HeaderSize + FuzzInputFormat.RecordSize, new FileInfo(input).Length);

        using var runJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(run, "run.json")));
        var replayPath = Path.Combine(run, "replay.json");
        var replay = FuzzArtifacts.ReadReplay(replayPath);
        Assert.Equal(failureId, replay.FailureId);
        var options = FuzzOptions.FromReplay(replay, Path.Combine(root.Path, "replays"), replayPath,
            TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30));
        Assert.Equal(Path.GetFullPath(input), options.InputFile);

        // A different seed proves the replay consumes input.bin rather than regenerating from the seed.
        using var replayed = new FuzzContext(Target, options.Seed + 1, options.Count, null,
            Path.Combine(root.Path, "replayed"), options.DurationReplay, options.InputFile);
        var again = await Assert.ThrowsAsync<FuzzFailureException>(() => FailOnBulkBytes(replayed));
        Assert.Equal(failureId, again.FailureId);
        Assert.Equal(failedAt, replayed.Steps);
        Assert.Equal(runJson.RootElement.GetProperty("traceHash").GetString(), replayed.TraceHash());
        Assert.Equal(replay.InputHash, replayed.Input.Hash());
    }

    [Fact]
    public async Task A_budget_stopped_duration_epoch_replays_every_step_it_executed()
    {
        using var root = new ScratchDirectory();
        var run = Path.Combine(root.Path, "run");
        // A duration epoch (count 1 is the campaign default it ignores) executed 37 steps before the stop.
        using (var context = new FuzzContext("budget-probe", 5, 1, TimeSpan.FromMinutes(5), run))
        {
            for (var i = 0; i < 37 && context.Next(); i++) context.Random.NextBytes(new byte[16]);
        }

        await FuzzArtifacts.WriteArtifactBudgetFailureAsync(run, "budget-probe", 5, 1, DateTimeOffset.UtcNow,
            1, 2, 1, 1, "", "", null, durationBound: true);

        var replay = FuzzArtifacts.ReadReplay(Path.Combine(run, "replay.json"));
        Assert.Equal("ARTIFACT_BUDGET_BUDGET-PROBE", replay.FailureId);
        Assert.True(replay.DurationBound);
        Assert.Equal(37, replay.Count);
        Assert.Equal("input.bin", replay.InputFile);
    }

    [Fact]
    public async Task A_budget_failure_drops_regenerable_logs_but_keeps_its_replay()
    {
        using var root = new ScratchDirectory();
        var run = Path.Combine(root.Path, "run");
        using (var context = new FuzzContext("budget-probe", 5, 3, null, run))
        {
            while (context.Next()) context.Trace("draw", context.Random.Next());
        }
        foreach (var log in new[] { "interesting.jsonl", FuzzOracleState.OutcomesFile, FuzzOracleState.QuiescentFile })
            File.WriteAllBytes(Path.Combine(run, log), new byte[1024 * 1024]);
        File.WriteAllText(Path.Combine(run, FuzzMarkers.FileName), "{}");

        await FuzzArtifacts.WriteArtifactBudgetFailureAsync(run, "budget-probe", 5, 3, DateTimeOffset.UtcNow,
            1, 2, 1, 1, "", "", null);

        Assert.True(FuzzArtifacts.DirectorySize(run) < 64 * 1024, $"{FuzzArtifacts.DirectorySize(run)} bytes kept");
        foreach (var kept in new[] { "input.bin", FuzzArtifacts.InputOffsetsFile, "run.json", "replay.json", FuzzMarkers.FileName })
            Assert.True(File.Exists(Path.Combine(run, kept)), kept);
        Assert.Equal("input.bin", FuzzArtifacts.ReadReplay(Path.Combine(run, "replay.json")).InputFile);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failure_stopped_while_writing_its_replay_is_repaired_from_its_result(bool truncate)
    {
        using var root = new ScratchDirectory();
        var run = Path.Combine(root.Path, "run");
        int failedAt;
        string failureId;
        using (var context = new FuzzContext(Target, 3032, 100_000, TimeSpan.FromMinutes(5), run))
        {
            var error = await Assert.ThrowsAsync<FuzzFailureException>(() => FailOnBulkBytes(context));
            failedAt = context.Steps;
            failureId = error.FailureId;
            await FuzzArtifacts.WriteResultAsync(context, DateTimeOffset.UtcNow, error);
        }
        // The budget killed the child after run.json was complete, while replay.json was being written.
        var replayPath = Path.Combine(run, "replay.json");
        var complete = File.ReadAllText(replayPath);
        if (truncate) File.WriteAllText(replayPath, complete[..(complete.Length / 2)]);
        else File.Delete(replayPath);

        await FuzzArtifacts.KeepFailureAfterBudgetStopAsync(run, Target, 3032, 100_000, DateTimeOffset.UtcNow,
            "Exhausted", 2, 1, "", "", null);

        var classified = FuzzFindingRegistry.Classify(new RunResult(Target, 3032, run, false, true));
        Assert.Equal(failureId, classified.Finding.FailureId);
        var replay = FuzzArtifacts.ReadReplay(replayPath);
        Assert.Equal(System.Text.Json.JsonSerializer.Deserialize<FuzzReplay>(complete,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }), replay);
        var options = FuzzOptions.FromReplay(replay, Path.Combine(root.Path, "replays"), replayPath,
            TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30));
        using var replayed = new FuzzContext(Target, options.Seed + 1, options.Count, null,
            Path.Combine(root.Path, "replayed"), options.DurationReplay, options.InputFile);
        var again = await Assert.ThrowsAsync<FuzzFailureException>(() => FailOnBulkBytes(replayed));
        Assert.Equal(failureId, again.FailureId);
        Assert.Equal(failedAt, replayed.Steps);
    }

    [Fact]
    public async Task A_failure_stopped_while_rewriting_its_result_keeps_its_complete_replay()
    {
        using var root = new ScratchDirectory();
        var run = Path.Combine(root.Path, "run");
        string failureId;
        using (var context = new FuzzContext(Target, 3032, 100_000, TimeSpan.FromMinutes(5), run))
        {
            var error = await Assert.ThrowsAsync<FuzzFailureException>(() => FailOnBulkBytes(context));
            failureId = error.FailureId;
            await FuzzArtifacts.WriteResultAsync(context, DateTimeOffset.UtcNow, error);
        }
        // After minimization the child rewrites run.json; the budget killed it half way.
        var runPath = Path.Combine(run, "run.json");
        var result = File.ReadAllText(runPath);
        File.WriteAllText(runPath, result[..(result.Length / 2)]);
        var replayPath = Path.Combine(run, "replay.json");
        var replay = File.ReadAllText(replayPath);

        Assert.Equal(failureId, FuzzArtifacts.RecordedFailureId(run));
        await FuzzArtifacts.KeepFailureAfterBudgetStopAsync(run, Target, 3032, 1, DateTimeOffset.UtcNow,
            "Exhausted", 2, 1, "", "", null);

        Assert.Equal(replay, File.ReadAllText(replayPath));
        using (var rebuilt = System.Text.Json.JsonDocument.Parse(File.ReadAllText(runPath)))
            Assert.Equal(failureId, rebuilt.RootElement.GetProperty("failureId").GetString());
        Assert.Equal(failureId, FuzzFindingRegistry.Classify(new RunResult(Target, 3032, run, false, true)).Finding.FailureId);
    }

    [Fact]
    public void A_killed_child_leaves_the_exact_number_of_steps_it_started()
    {
        using var root = new ScratchDirectory();
        var run = Path.Combine(root.Path, "run");
        // No novelty and no heartbeat: the lazily written offsets are still buffered, as when the runner
        // kills a child between heartbeats. The context is not disposed.
        var context = new FuzzContext("steps-probe", 5, 1, TimeSpan.FromMinutes(5), run);
        for (var i = 0; i < 25 && context.Next(); i++) context.Random.NextBytes(new byte[16]);

        Assert.Equal(25, FuzzArtifacts.ExecutedSteps(run));
        context.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_hung_or_crashed_duration_epoch_replays_to_its_last_step(bool hung)
    {
        using var root = new ScratchDirectory();
        var run = Path.Combine(root.Path, "run");
        // A nightly duration epoch (no --count, so the campaign count is 100) ran 400 steps, then hung or crashed.
        var context = new FuzzContext("hang-probe", 5, 100, TimeSpan.FromMinutes(5), run);
        for (var i = 0; i < 400 && context.Next(); i++) context.Random.NextBytes(new byte[16]);

        await FuzzArtifacts.WriteAbnormalTerminationAsync(run, "hang-probe", 5, 100, DateTimeOffset.UtcNow,
            hung ? -1 : 134, hung, "", "", null, durationBound: true);

        var replay = FuzzArtifacts.ReadReplay(Path.Combine(run, "replay.json"));
        Assert.Equal(hung ? "HANG_HANG-PROBE" : "CHILD_EXIT_HANG-PROBE_134", replay.FailureId);
        Assert.True(replay.DurationBound);
        Assert.Equal(400, replay.Count);
        context.Dispose();
    }

    [Fact]
    public async Task A_failure_stopped_before_its_first_result_keeps_its_identity_and_reaches_its_step()
    {
        using var root = new ScratchDirectory();
        var run = Path.Combine(root.Path, "run");
        // A duration epoch failed and recorded its identity and failure text; the budget killed it while it
        // computed its first result (hashing the input), so no run.json or replay.json exists. Not disposed.
        var context = new FuzzContext(Target, 3032, 100, TimeSpan.FromMinutes(5), run);
        var error = await Assert.ThrowsAsync<FuzzFailureException>(() => FailOnBulkBytes(context));
        var failedAt = context.Steps;
        await FuzzArtifacts.WriteFailureIdentityAsync(run, error.FailureId);
        File.WriteAllText(Path.Combine(run, "failure-before-minimization.txt"), error.ToString());

        Assert.Equal(error.FailureId, FuzzArtifacts.RecordedFailureId(run));
        await FuzzArtifacts.KeepFailureAfterBudgetStopAsync(run, Target, 3032, 100, DateTimeOffset.UtcNow,
            "Exhausted", 2, 1, "", "", null, durationBound: true);

        var replayPath = Path.Combine(run, "replay.json");
        var replay = FuzzArtifacts.ReadReplay(replayPath);
        Assert.Equal(error.FailureId, replay.FailureId);
        Assert.True(replay.DurationBound);
        Assert.Equal(failedAt, replay.Count);
        Assert.Equal(error.FailureId, FuzzFindingRegistry.Classify(new RunResult(Target, 3032, run, false, true)).Finding.FailureId);
        var options = FuzzOptions.FromReplay(replay, Path.Combine(root.Path, "replays"), replayPath,
            TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30));
        using (var replayed = new FuzzContext(Target, options.Seed + 1, options.Count, null,
            Path.Combine(root.Path, "replayed"), options.DurationReplay, options.InputFile))
        {
            var again = await Assert.ThrowsAsync<FuzzFailureException>(() => FailOnBulkBytes(replayed));
            Assert.Equal(error.FailureId, again.FailureId);
            Assert.Equal(failedAt, replayed.Steps);
        }
        context.Dispose();
    }

    /// <summary>Draws 64 KiB per step and fails once a step's bytes hash below a threshold.</summary>
    private static Task FailOnBulkBytes(FuzzContext context)
    {
        var bytes = new byte[64 * 1024];
        while (context.Next())
        {
            context.Random.NextBytes(bytes);
            var digest = SHA256.HashData(bytes);
            context.Trace("bulk", Convert.ToHexString(digest));
            context.Check(digest[0] >= 8 || context.Steps <= 10, "Bulk bytes reached the failure condition.");
        }
        return Task.CompletedTask;
    }
}
