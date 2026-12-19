using LiteDB.Fuzz.SelfTests;
using LiteDB.Fuzz.Targets;
using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>
/// Each check of the vector target must fail, with its own failure ID, on the violation it exists
/// for, and pass on the sound case next to it. The tests drive the target's own query and mutation
/// code on installed ring graphs. They switch a process-wide test hook, so they share the serial
/// oracle collection.
/// </summary>
[Collection(OracleSelfTestCollection.Name)]
public sealed class VectorOracleSelfTest_Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litedb-vector-oracles-" + Guid.NewGuid().ToString("N"));

    public VectorOracleSelfTest_Tests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Exhaustive_query_must_return_the_exact_top_k()
    {
        using var context = new FuzzContext("vector", 0, 1, null, Path.Combine(_root, "oracle"));
        // Id 36 hangs off a level-one link only, so no level-zero search reaches it. Top-19 of 72
        // explores 76 candidates and must contain it; without it the 19th result is one step too far.
        var split = this.Fixture(VectorRingFixture.Shape.UpperLevelOnly);
        var failure = Assert.Throws<FuzzFailureException>(() => VectorOracleSelfTest.Query(context, split, 36, 19));
        Assert.Equal("VECTOR_VECTOREXACTORACLE_L17", failure.FailureId);
        // A query that explores fewer candidates than there are vectors asserts no recall.
        VectorOracleSelfTest.Query(context, split, 36, 4);
        VectorOracleSelfTest.Query(context, this.Fixture(VectorRingFixture.Shape.Closed), 36, 19);
    }

    [Fact]
    public void Exhaustive_query_accepts_a_tie_the_engine_breaks_in_float_precision()
    {
        using var context = new FuzzContext("vector", 0, 1, null, Path.Combine(_root, "oracle"));
        // Seed 1775876377 step 30896 (3-D Euclidean, Top-19 of 73): ids 27 and 12 lie 2e-8 apart in double
        // precision, and the engine, subtracting float32 components, orders them the other way (6e-8).
        // The oracle used a 1e-9 tie tolerance and failed although the result is exact to the engine's
        // precision. 18 closer vectors, then the two candidates for the 19th place.
        var closer = Enumerable.Range(1, 18).Select(i => i * 0.06).ToArray();
        const double id27 = 1.258497557059, id12 = 1.258497576884;
        var live = closer.Concat(new[] { id27, id12, 1.26674, 1.27443 }).ToArray();
        VectorExactOracle.Verify(context, 19, live, closer.Append(id12));
        // A vector missed by more than the score tolerance still fails.
        var failure = Assert.Throws<FuzzFailureException>(() =>
            VectorExactOracle.Verify(context, 19, live, closer.Append(1.26674)));
        Assert.Equal("VECTOR_VECTOREXACTORACLE_L17", failure.FailureId);
    }

    [Fact]
    public void A_delete_must_not_hide_a_neighbour_it_did_not_report()
    {
        using var context = new FuzzContext("vector", 0, 1, null, Path.Combine(_root, "oracle"));
        // Only id 68 links ids 67 and 69. Without the index's repair its delete hides id 67.
        var failure = Assert.Throws<FuzzFailureException>(() =>
            VectorOracleSelfTest.Delete(context, this.Fixture(VectorRingFixture.Shape.Bridged), 68, repair: false));
        Assert.Equal("VECTOR_VECTORNEIGHBORORACLE_L62", failure.FailureId);
        Assert.Contains("0 reported", failure.Message);
        VectorOracleSelfTest.Delete(context, this.Fixture(VectorRingFixture.Shape.Bridged), 68, repair: true);
    }

    [Fact]
    public void A_hidden_neighbour_the_delete_counted_as_not_relinked_is_accepted()
    {
        using var context = new FuzzContext("vector", 0, 1, null, Path.Combine(_root, "oracle"));
        // No candidate can take a link to id 103: the delete commits, counts one vector, and the
        // check accepts exactly that one. With the repair off nothing is counted, and it fails.
        VectorOracleSelfTest.Delete(context, this.Fixture(VectorRingFixture.Shape.Stranded), 100, repair: true);
        var failure = Assert.Throws<FuzzFailureException>(() =>
            VectorOracleSelfTest.Delete(context, this.Fixture(VectorRingFixture.Shape.Stranded), 100, repair: false));
        Assert.Equal("VECTOR_VECTORNEIGHBORORACLE_L62", failure.FailureId);
    }

    [Fact]
    public void A_flagged_index_at_fuzz_size_is_a_failure_of_its_own()
    {
        using var context = new FuzzContext("vector", 0, 1, null, Path.Combine(_root, "oracle"));
        // Id 11 does not link back to id 10, as in graphs of older writers: the delete defers repair.
        var file = this.Fixture(VectorRingFixture.Shape.Asymmetric);
        var failure = Assert.Throws<FuzzFailureException>(() => VectorOracleSelfTest.Delete(context, file, 10, repair: true));
        Assert.Equal("VECTOR_VECTORNEIGHBORORACLE_L69", failure.FailureId);
        // A flagged index answers by exact scan: every query is held to the exact Top-K.
        VectorOracleSelfTest.Query(context, file, 36, 2);
    }

    private string Fixture(VectorRingFixture.Shape shape)
    {
        var file = Path.Combine(_root, shape + "-" + Guid.NewGuid().ToString("N") + ".db");
        VectorRingFixture.Create(file, shape);
        return file;
    }
}
