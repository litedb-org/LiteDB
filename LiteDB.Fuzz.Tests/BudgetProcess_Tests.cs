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
        using (var run = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Directory, "run.json"))))
            Assert.Equal(recordedId, run.RootElement.GetProperty("failureId").GetString());

        // The kept artifact still replays to the same failure, from its recorded input.
        File.Delete(Path.Combine(root.Path, "retained.bin"));
        var replayPath = Path.Combine(result.Directory, "replay.json");
        var replay = FuzzArtifacts.ReadReplay(replayPath);
        Assert.Equal(recordedId, replay.FailureId);
        var replayOptions = FuzzOptions.FromReplay(replay, Path.Combine(root.Path, "replays"), replayPath,
            TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30));
        using var replayed = new FuzzContext(target.Name, replayOptions.Seed + 1, replayOptions.Count, null,
            Path.Combine(root.Path, "replayed"), replayOptions.DurationReplay, replayOptions.InputFile);
        var again = await Assert.ThrowsAsync<FuzzFailureException>(() => target.RunAsync(replayed));
        Assert.Equal(recordedId, again.FailureId);
        Assert.Equal(BudgetFailureSelfTestFuzzer.FailingStep, replayed.Steps);
    }
}
