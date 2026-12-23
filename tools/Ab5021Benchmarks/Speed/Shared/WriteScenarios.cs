using LiteDB;

namespace SpeedReport;

/// <summary>
/// Writes on an initially empty collection with a unique secondary index on Key. Entities or documents are built
/// untimed in Prepare. Slot s updates and deletes the documents that slot s inserted.
/// </summary>
internal static class WriteScenarios
{
    private const int SingleBase = 1_000_000;
    private const int BulkBase = 5_000_000;

    public static IEnumerable<Scenario> Build<T>(LiteDatabase db, Access<T> api, Func<int, Random, T> make, Sizes sizes)
    {
        var col = api.Collection;
        var items = Array.Empty<T>();
        var ids = Array.Empty<BsonValue>();
        void Items(int slot, int baseId, int count, int salt)
        {
            var random = new Random(slot * 31 + salt);
            items = Enumerable.Range(1, count).Select(i => make(baseId + slot * count + i, random)).ToArray();
        }
        // Reads the documents back by id and by the secondary index.
        void Stored(int _)
        {
            foreach (var item in items.Where((_, i) => i % 97 == 0))
            {
                var id = api.Id(item);
                Check.That(api.Value(col.FindById(id)) == api.Value(item), "stored value");
                Check.That(api.Id(col.FindOne("Key = @0", new BsonValue(id * 17))) == id, "stored index key");
            }
        }

        yield return new Scenario("insert_single", sizes.Singles, 1, _ =>
        {
            foreach (var item in items) col.Insert(item);
        }) { Prepare = slot => Items(slot, SingleBase, sizes.Singles, 1), Verify = Stored };

        yield return new Scenario("update_single", sizes.Singles, 1, _ =>
        {
            foreach (var item in items) Check.That(col.Update(item), "update");
        }) { Prepare = slot => Items(slot, SingleBase, sizes.Singles, 2), Verify = Stored };

        yield return new Scenario("delete_single", sizes.Singles, 1, _ =>
        {
            foreach (var id in ids) Check.That(col.Delete(id), "delete");
        })
        {
            Prepare = slot => ids = Enumerable.Range(1, sizes.Singles).Select(i => new BsonValue(SingleBase + slot * sizes.Singles + i)).ToArray(),
            Verify = _ => Check.That(ids.All(id => col.FindById(id) == null), "deleted documents are gone")
        };

        yield return new Scenario("insert_bulk", sizes.Bulk, 1, _ =>
        {
            Check.That(db.BeginTrans(), "begin bulk insert");
            Check.That(col.Insert(items) == items.Length, "bulk insert count");
            Check.That(db.Commit(), "commit bulk insert");
        })
        {
            Prepare = slot => Items(slot, BulkBase, sizes.Bulk, 3),
            Verify = slot =>
            {
                Stored(slot);
                Check.That(col.Count() == (slot + 1) * sizes.Bulk, "documents after bulk insert");
            }
        };

        yield return new Scenario("update_bulk", sizes.Bulk, 1, _ =>
        {
            Check.That(db.BeginTrans(), "begin bulk update");
            Check.That(col.Update(items) == items.Length, "bulk update count");
            Check.That(db.Commit(), "commit bulk update");
        }) { Prepare = slot => Items(slot, BulkBase, sizes.Bulk, 4), Verify = Stored };
    }
}
