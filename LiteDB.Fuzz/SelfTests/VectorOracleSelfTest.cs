using LiteDB.Engine;
using LiteDB.Fuzz.Targets;
using LiteDB.Vector;

namespace LiteDB.Fuzz.SelfTests;

/// <summary>
/// Runs the vector target's own query and mutation checks on a <see cref="VectorRingFixture"/>, so
/// <c>LiteDB.Fuzz.Tests</c> can show each check failing on the violation it exists for and passing
/// on the sound case. The checks are the target's code, not copies.
/// </summary>
internal static class VectorOracleSelfTest
{
    /// <summary>A Top-K query for one stored vector's own value, through the target's query contract.</summary>
    internal static void Query(FuzzContext context, string filename, int id, int k)
    {
        using var db = new LiteDatabase(filename);
        var rows = db.GetCollection<VectorFuzzer.VectorDocument>("vectors");
        var model = rows.FindAll().ToDictionary(document => document.Id);
        VectorFuzzer.Query(context, rows, model, model[id].Embedding, VectorDistanceMetric.Cosine, k,
            VectorNeighborOracle.Deferred(db));
    }

    /// <summary>
    /// One delete through the target's mutation path. <paramref name="repair"/> false switches off
    /// the index's neighbour repair: the defect the neighbour check exists to catch.
    /// </summary>
    internal static void Delete(FuzzContext context, string filename, int id, bool repair)
    {
        VectorIndexService.SkipNeighborRepair = !repair;
        try
        {
            using var db = new LiteDatabase(filename);
            var rows = db.GetCollection<VectorFuzzer.VectorDocument>("vectors");
            var model = rows.FindAll().ToDictionary(document => document.Id);
            VectorFuzzer.Mutate(context, db, rows, model, id, null, VectorDistanceMetric.Cosine);
        }
        finally
        {
            VectorIndexService.SkipNeighborRepair = false;
        }
    }
}
