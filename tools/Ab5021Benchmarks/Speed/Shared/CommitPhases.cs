using AllocationReport;
using LiteDB;

namespace SpeedReport;

/// <summary>
/// Splits writes into the commits and the automatic checkpoints that follow them. Single writes use small runtime-mapped
/// documents and one automatic transaction each, the bulk insert heavy ones and one transaction. Durable commits are off.
/// </summary>
internal static class CommitPhases
{
    public static IEnumerable<Scenario> Build(LiteDatabase db, ILiteCollection<SmallEntity> col, ILiteCollection<HeavyEntity> bulk, Sizes sizes)
    {
        const int idBase = 1_000_000;
        var automatic = db.CheckpointSize;
        Check.That(automatic == 1000, "both libraries checkpoint after 1,000 log pages by default");
        var items = Array.Empty<SmallEntity>();
        var ids = Array.Empty<BsonValue>();
        var documents = 0;

        void Entities(int first, int salt)
        {
            var random = new Random(first * 31 + salt);
            items = Enumerable.Range(first, sizes.Singles).Select(id => Data.Small(id, random)).ToArray();
            ids = items.Select(item => new BsonValue(item.Id)).ToArray();
        }
        void Insert(int _) { foreach (var item in items) col.Insert(item); }
        void Update(int _) { foreach (var item in items) Check.That(col.Update(item), "update"); }
        void Delete(int _) { foreach (var id in ids) Check.That(col.Delete(id), "delete"); }
        void Stored(int _) => Check.That(col.FindById(ids[^1])?.Value == items[^1].Value, "stored value");

        // Each operation runs with automatic checkpoints, without them, and then only the one checkpoint left over.
        foreach (var checkpoints in new[] { true, false })
        {
            var suffix = checkpoints ? "auto_checkpoint" : "no_checkpoint";
            var start = idBase + (checkpoints ? 0 : 100_000);
            void EmptyLog()
            {
                db.CheckpointSize = checkpoints ? automatic : 0;
                db.Checkpoint();
            }
            yield return new Scenario("insert_" + suffix, sizes.Singles, 1, Insert)
            {
                Prepare = slot => { Entities(start + slot * sizes.Singles, 1); EmptyLog(); }, Verify = Stored
            };
            yield return new Scenario("update_" + suffix, sizes.Singles, 1, Update)
            {
                Prepare = slot => { Entities(start + slot * sizes.Singles, 2); EmptyLog(); }, Verify = Stored
            };
            yield return new Scenario("delete_" + suffix, sizes.Singles, 1, Delete)
            {
                Prepare = slot => { Entities(start + slot * sizes.Singles, 2); EmptyLog(); },
                Verify = _ => Check.That(ids.All(id => col.FindById(id) == null), "deleted documents are gone")
            };

            var heavy = Array.Empty<HeavyEntity>();
            yield return new Scenario("insert_bulk_heavy_" + suffix, sizes.Bulk, 1, _ =>
            {
                Check.That(db.BeginTrans(), "begin bulk insert");
                Check.That(bulk.Insert(heavy) == heavy.Length, "bulk insert count");
                Check.That(db.Commit(), "commit bulk insert");
            })
            {
                Prepare = slot =>
                {
                    var random = new Random(start + slot);
                    var first = start + slot * sizes.Bulk;
                    heavy = Enumerable.Range(first, sizes.Bulk).Select(id => Data.Heavy(id, random)).ToArray();
                    EmptyLog();
                },
                Verify = _ => Check.That(heavy.All(item => bulk.FindById(item.Id)?.Body == item.Body), "stored bulk documents")
            };
        }
        yield return new Scenario("checkpoint_after_inserts", 1, sizes.Singles, _ => db.Checkpoint())
        {
            Prepare = slot =>
            {
                Entities(idBase + 200_000 + slot * sizes.Singles, 1);
                db.CheckpointSize = 0;
                db.Checkpoint();
                Insert(slot);
                documents += items.Length;
            },
            Verify = slot => { Stored(slot); Check.That(col.Count() == documents, "documents after the checkpoint"); }
        };
    }
}
