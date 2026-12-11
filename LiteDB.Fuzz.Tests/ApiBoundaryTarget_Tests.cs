using LiteDB.Fuzz.Targets;
using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>
/// api-boundary used to keep one new collection per step and ran out of header space at step 348 on every
/// seed (#3032). It now drops that collection and checks the header limit explicitly.
/// </summary>
[Collection(OracleSelfTestCollection.Name)]
public sealed class ApiBoundaryTarget_Tests
{
    [Fact]
    public async Task Steps_do_not_accumulate_collection_names()
    {
        using var root = new ScratchDirectory();
        var run = Path.Combine(root.Path, "run");
        using (var context = new FuzzContext("api-boundary", 1, 5, null, run))
            await new ApiBoundaryFuzzer().RunAsync(context);

        using var db = new LiteDatabase(Path.Combine(run, "api-boundary.db"));
        Assert.DoesNotContain(db.GetCollectionNames(), name => name.StartsWith("under_score_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(ApiBoundaryFuzzer.CapacityInterval * 3)]
    public void A_full_header_refuses_with_the_documented_exception_and_stays_usable(int step)
    {
        using var root = new ScratchDirectory();
        using var context = new FuzzContext("api-boundary", 1, step, null, Path.Combine(root.Path, "run"));
        while (context.Steps < step) context.Next();
        FuzzMarkers.Reset();

        ApiBoundaryFuzzer.CollectionCapacity(context);

        FuzzMarkers.Write(context);
        var markers = File.ReadAllText(Path.Combine(context.DirectoryPath, FuzzMarkers.FileName));
        Assert.Contains("situation:api-boundary-header-refusal", markers);
        Assert.Contains("situation:api-boundary-header-space-reused", markers);

        Assert.True((int)context.Metrics["apiBoundaryHeaderCapacity"] > 100);
        var clean = File.ReadAllLines(Path.Combine(context.DirectoryPath, FuzzOracleState.ConnectionCleanFile));
        Assert.Contains(clean, line => line.Contains("\"CapacityDispose\"", StringComparison.Ordinal));
        Assert.Contains(clean, line => line.Contains("\"CapacityReopenDispose\"", StringComparison.Ordinal));
        var outcomes = File.ReadAllLines(Path.Combine(context.DirectoryPath, FuzzOracleState.OutcomesFile));
        foreach (var op in new[] { "CapacityOpen", "CapacityInsert", "CapacityClose", "CapacityDrop", "CapacityReuse", "CapacityReopenClose" })
            Assert.Contains(outcomes, line => line.Contains($"\"op\":\"{op}\"", StringComparison.Ordinal));
        // The refused insert is recorded as such, not as a hang or a pass.
        Assert.Contains(outcomes, line => line.Contains("\"op\":\"CapacityInsert\"", StringComparison.Ordinal) &&
            !line.Contains("\"outcome\":\"ok\"", StringComparison.Ordinal) && !line.Contains("\"outcome\":\"hang\"", StringComparison.Ordinal));
    }

    [Fact]
    public void The_capacity_check_draws_its_name_length_from_the_input()
    {
        var lengths = new HashSet<int>();
        var capacities = new HashSet<int>();
        for (var seed = 1; seed <= 6; seed++)
        {
            using var root = new ScratchDirectory();
            using var context = new FuzzContext("api-boundary", seed, 1, null, Path.Combine(root.Path, "run"));
            context.Next();
            ApiBoundaryFuzzer.CollectionCapacity(context);
            var length = (int)context.Metrics["apiBoundaryStemLength"];
            Assert.InRange(length, 0, ApiBoundaryFuzzer.MaximumStemLength);
            lengths.Add(length);
            capacities.Add((int)context.Metrics["apiBoundaryHeaderCapacity"]);
            // Replaying the recorded input reproduces the length.
            using var replay = new FuzzContext("api-boundary", seed + 100, 1, null, Path.Combine(root.Path, "replay"),
                false, Path.Combine(root.Path, "run", "input.bin"));
            replay.Next();
            ApiBoundaryFuzzer.CollectionCapacity(replay);
            Assert.Equal(length, (int)replay.Metrics["apiBoundaryStemLength"]);
        }
        Assert.True(lengths.Count >= 4, string.Join(", ", lengths));
        Assert.True(capacities.Count >= 4, string.Join(", ", capacities));
    }
}
