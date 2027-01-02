using LiteDB;

namespace AllocationReport;

/// <summary>
/// Write scenarios on a per-API, per-entity collection with a unique secondary index on Key.
/// Entities or documents are built in Prepare, outside the window: the BsonDocument API is
/// therefore measured as engine + BSON cost only, and the typed APIs add their mapping cost.
/// Slot s of update/upsert/delete addresses the documents inserted by slot s of insert_single.
/// </summary>
internal static class WriteScenarios
{
    private const int SingleBase = 1_000_000;
    private const int BulkBase = 5_000_000;

    public static IEnumerable<Scenario> Typed<T>(string api, string entity, LiteDatabase db, ILiteCollection<T> col,
        Func<int, Random, T> make, int n)
    {
        T[] items = Array.Empty<T>();
        BsonValue[] ids = Array.Empty<BsonValue>();
        void Build(int slot, int baseId, int salt)
        {
            var random = new Random(slot * 31 + salt);
            items = Enumerable.Range(0, n).Select(i => make(baseId + slot * n + i + 1, random)).ToArray();
            ids = Enumerable.Range(0, n).Select(i => new BsonValue(baseId + slot * n + i + 1)).ToArray();
        }

        yield return new Scenario(api, entity, "insert_single", n, 1, () =>
        {
            foreach (var item in items) col.Insert(item);
        }) { Writes = true, Prepare = slot => Build(slot, SingleBase, 1) };

        yield return new Scenario(api, entity, "update_single", n, 1, () =>
        {
            foreach (var item in items) Check.That(col.Update(item), "update");
        }) { Writes = true, Prepare = slot => Build(slot, SingleBase, 2) };

        yield return new Scenario(api, entity, "upsert_single", n, 1, () =>
        {
            foreach (var item in items) Check.That(!col.Upsert(item), "upsert updates");
        }) { Writes = true, Prepare = slot => Build(slot, SingleBase, 3) };

        yield return new Scenario(api, entity, "delete_single", n, 1, () =>
        {
            foreach (var id in ids) Check.That(col.Delete(id), "delete");
        }) { Writes = true, Prepare = slot => Build(slot, SingleBase, 4) };

        yield return new Scenario(api, entity, "insert_bulk", 1, n, () =>
        {
            Check.That(db.BeginTrans(), "begin bulk");
            Check.That(col.Insert(items) == n, "bulk insert count");
            Check.That(db.Commit(), "commit bulk");
        }) { Writes = true, Prepare = slot => Build(slot, BulkBase, 5) };

        yield return new Scenario(api, entity, "update_bulk", 1, n, () =>
        {
            Check.That(db.BeginTrans(), "begin bulk update");
            Check.That(col.Update(items) == n, "bulk update count");
            Check.That(db.Commit(), "commit bulk update");
        }) { Writes = true, Prepare = slot => Build(slot, BulkBase, 6) };
    }

    public static IEnumerable<Scenario> Documents(string entity, LiteDatabase db, ILiteCollection<BsonDocument> col,
        Func<int, Random, BsonDocument> make, int n)
    {
        // Same scenarios as Typed: a BsonDocument collection is an ILiteCollection<BsonDocument>.
        return Typed("doc", entity, db, col, make, n);
    }
}
