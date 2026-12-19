namespace LiteDB.Fuzz.Targets;

/// <summary>
/// A query that explores at least as many candidates as there are live vectors visits every node
/// the root reaches at level zero, so its results are the exact Top-K: nothing outside them may be closer
/// than the worst of them. Scores are "smaller is closer"; near-ties within the score tolerance (1e-5, as the
/// score check; the engine subtracts float32 components) may break either way. Fails on a level-zero split,
/// a stale or missing node, or a search that stops early. Lower-ef recall is not asserted (issue #3156).
/// </summary>
internal static class VectorExactOracle
{
    internal static void Verify(FuzzContext context, int k, IEnumerable<double> live, IEnumerable<double> returned)
    {
        var all = live.OrderBy(score => score).ToArray();
        var kth = all[k - 1];
        var worst = returned.DefaultIfEmpty(double.PositiveInfinity).Max();
        context.Check(worst <= kth + 1e-5 * Math.Max(1d, Math.Abs(kth)),
            $"Exhaustive vector Top-{k} over {all.Length} vectors missed a closer vector.");
    }
}
