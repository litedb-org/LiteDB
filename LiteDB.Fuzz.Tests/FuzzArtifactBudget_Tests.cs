using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>The artifact budget holds the whole root, active runs included, to one limit (#3032).</summary>
public sealed class FuzzArtifactBudget_Tests
{
    [Fact]
    public void Concurrent_runs_cannot_each_grow_to_the_whole_budget()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 1000, 2, refresh: TimeSpan.Zero);
        var first = Run(root, "first", budget);
        var second = Run(root, "second", budget);

        // Each run is below the limit on its own (the old per-run check passed both); together they exceed it.
        Write(first, 600);
        Write(second, 550);
        Assert.True(FuzzArtifacts.DirectorySize(first) < budget.MaxBytes);
        Assert.True(FuzzArtifacts.DirectorySize(second) < budget.MaxBytes);

        var verdicts = new[] { budget.Poll(first), budget.Poll(second) };

        // Exactly one run is stopped: the larger, which holds more than its share (1000 / 2 slots).
        Assert.Equal(FuzzBudgetVerdict.Offender, verdicts[0]);
        Assert.Equal(FuzzBudgetVerdict.Continue, verdicts[1]);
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
    public void A_run_within_its_share_is_stopped_as_exhaustion_not_as_an_offender()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.Zero);
        // Evidence retained from an earlier failure: not an active run.
        Write(Path.Combine(root.Path, "retained"), 900);
        var small = Run(root, "small", budget);
        var smaller = Run(root, "smaller", budget);
        Write(small, 120);
        Write(smaller, 30);

        // The root holds 1050 bytes: the largest active run is stopped, but 120 bytes is within its
        // 250-byte share, so it is not blamed with an ARTIFACT_BUDGET finding.
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(smaller));
        Assert.Equal(FuzzBudgetVerdict.Exhausted, budget.Poll(small));
        Assert.Equal(FuzzBudgetVerdict.Continue, budget.Poll(smaller));
    }

    [Fact]
    public void The_gate_counts_active_runs()
    {
        using var root = new ScratchDirectory();
        var budget = new FuzzArtifactBudget(root.Path, 1000, 4, refresh: TimeSpan.Zero);
        var active = Run(root, "active", budget);
        Assert.False(budget.Exhausted());
        Write(active, 1000);
        Assert.True(budget.Exhausted());
        Assert.Equal(1000, budget.Used);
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
