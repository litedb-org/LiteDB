namespace LiteDB.Fuzz.Targets;

/// <summary>
/// A query that explores at least as many candidates as there are live vectors visits every node
/// the root reaches at level zero, so on a sound graph its results are the exact Top-K: nothing
/// outside them may be closer than the worst of them. Scores are "smaller is closer"; ties may be
/// broken either way. This fails on a level-zero split, a stale or missing node, or a search that
/// stops early. Recall of queries that explore less is not asserted (issue #3156).
/// </summary>
internal static class VectorExactOracle
{
    internal static void Verify(FuzzContext context, int k, IEnumerable<double> live, IEnumerable<double> returned)
    {
        var all = live.OrderBy(score => score).ToArray();
        var kth = all[k - 1];
        var worst = returned.DefaultIfEmpty(double.PositiveInfinity).Max();
        context.Check(worst <= kth + 1e-9 * Math.Max(1d, Math.Abs(kth)),
            $"Exhaustive vector Top-{k} over {all.Length} vectors missed a closer vector.");
    }
}
