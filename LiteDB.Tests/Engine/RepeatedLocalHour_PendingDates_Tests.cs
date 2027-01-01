using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Regressions;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>Queries and changes in a file whose wrong date keys cannot be corrected yet.</summary>
    public partial class RepeatedLocalHour_Tests
    {
        /// <summary>What a transaction or a newer snapshot sees says nothing about the keys that others still see.</summary>
        [Theory]
        [InlineData("delete")]
        [InlineData("update")]
        [InlineData("upsert")]
        [InlineData("drop index")]
        [InlineData("drop collection")]
        public void Wrong_keys_stay_known_after_a_rollback_and_for_older_readers(string change)
        {
            using var local = new LocalZone("UTC");
            using var file = new TempFile();
            CreatePending(file.Filename, x => x.EnsureIndex("rows", RowsByT, "$.t", false),
                (Row(1, OldKey(DateTime.MaxValue, 3), 1), Row(1, DateTime.MaxValue, 1)), (Row(2, 2, 2), Row(2, 2, 2)));

            void Change(LiteDatabase db)
            {
                var rows = db.GetCollection("rows");
                if (change == "delete") rows.Delete(1).Should().BeTrue();
                if (change == "update") rows.Update(Row(1, 5, 1)).Should().BeTrue();
                if (change == "upsert") rows.Upsert(Row(1, 5, 1)).Should().BeFalse();
                if (change == "drop index") rows.DropIndex(RowsByT).Should().BeTrue();
                if (change == "drop index") rows.EnsureIndex(RowsByT, "$.t").Should().BeTrue();
                if (change == "drop collection")
                {
                    db.DropCollection("rows").Should().BeTrue();
                    rows.EnsureIndex(RowsByT, "$.t").Should().BeTrue();
                    rows.Insert(Row(3, 3, 3));
                    // indexes that can take over the pages of the old one
                    foreach (var name in new[] { "a", "b", "c", "d" })
                    {
                        db.GetCollection(name).EnsureIndex(RowsByT, "$.t");
                        db.GetCollection(name).Count("$.t = @0", DateTime.MaxValue).Should().Be(0);
                    }
                }
                rows.Count("$.t = @0", DateTime.MaxValue).Should().Be(change == "drop index" ? 1 : 0);
            }

            if (change != "drop collection") using (var db = new LiteDatabase(file.Filename)) // not possible in a transaction
            {
                db.BeginTrans();
                Change(db);
                db.Rollback();
                db.GetCollection("rows").Count("$.t = @0", DateTime.MaxValue).Should().Be(1);
            }
            using (var db = new LiteDatabase(file.Filename))
            {
                db.BeginTrans();
                db.GetCollection("rows").Count().Should().Be(2);
                System.Threading.Tasks.Task.Factory.StartNew(() => Change(db), System.Threading.Tasks.TaskCreationOptions.LongRunning).GetAwaiter().GetResult();
                db.GetCollection("rows").Count("$.t = @0", DateTime.MaxValue).Should().Be(1);
                db.Commit();
            }
        }

        /// <summary>While the correction is pending, all ids are read before the first document is deleted.</summary>
        [Fact]
        public void A_failing_source_of_ids_does_not_stop_the_database()
        {
            using var local = new LocalZone("UTC");
            using var file = new TempFile();
            CreatePending(file.Filename, x => { }, (Row(1, 1, 1), Row(1, 1, 1)), (Row(2, 2, 2), Row(2, 2, 2)));
            IEnumerable<BsonValue> Ids() { yield return 1; throw new IOException("the caller's file"); }

            using var engine = new LiteEngine(file.Filename);
            engine.Invoking(x => x.Delete("rows", Ids())).Should().Throw<IOException>().WithMessage("the caller's file");
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            OrderedIndexFixtures.Pending(db).Should().BeTrue();
            db.GetCollection("rows").Count().Should().Be(2);
            db.GetCollection("rows").Delete(1).Should().BeTrue();
        }

        /// <summary>The primary key of a new collection can begin where a dropped index began.</summary>
        [Fact]
        public void A_new_collection_can_use_the_pages_of_an_index_in_a_wrong_order()
        {
            using var local = new LocalZone("UTC");
            using var file = new TempFile();
            BsonValue Time(int i) => new DateTime(9999, 12, 31, i, 0, 0, DateTimeKind.Utc);
            CreatePending(file.Filename, x =>
            {
                x.EnsureIndex("rows", RowsByT, "$.t", false);
                x.Insert("rows", Enumerable.Range(1, 10).Select(i => Row(i, Time(i), i)), BsonAutoId.Int32);
                InTransaction(x, transaction =>
                {
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, "rows", false);
                    LinkInOrder(new IndexService(snapshot, Collation.Binary, uint.MaxValue), snapshot.CollectionPage.GetCollectionIndex(RowsByT), key => -key.UtcInstant.Ticks);
                    return true;
                });
            });

            using var db = new LiteDatabase(file.Filename);
            OrderedIndexFixtures.Pending(db).Should().BeTrue();
            db.GetCollection("rows").Count("$.t = @0", Time(3)).Should().Be(1);
            db.DropCollection("rows").Should().BeTrue();
            foreach (var name in new[] { "a", "b", "c", "d" })
            {
                var rows = db.GetCollection(name);
                for (var i = 1; i < 10; i++) rows.Insert(Row(Time(i), 0, i));
                rows.Update(Row(Time(3), 1, 3)).Should().BeTrue();
                rows.FindById(Time(3))["t"].AsInt32.Should().Be(1);
                rows.Delete(Time(4)).Should().BeTrue();
                rows.Invoking(x => x.Insert(Row(Time(3), 1, 3))).Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
                rows.Count().Should().Be(8);
            }
        }

        /// <summary>The planner passes an index with wrong keys over, but still finds the others and impossible filters.</summary>
        [Fact]
        public void Another_index_is_used_instead_of_one_with_wrong_keys()
        {
            using var local = new LocalZone("UTC");
            using var file = new TempFile();
            CreatePending(file.Filename, x => { x.EnsureIndex("rows", RowsByT, "$.t", false); x.EnsureIndex("rows", "n", "$.n", false); },
                (Row(OldKey(DateTime.MaxValue, 3), OldKey(DateTime.MaxValue, 3), 1), Row(DateTime.MaxValue, DateTime.MaxValue, 1)), (Row(2, 2, 2), Row(2, 2, 2)));
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            var query = rows.Query().Where("$.t = @0 AND $.n > 0", DateTime.MaxValue);
            query.GetPlan()["index"]["name"].AsString.Should().Be("n");
            query.Count().Should().Be(1);
            foreach (var filter in new[] { "$.n = 1 AND $.n = 2", "$.n > 3 AND $.n < 2" })
            {
                rows.Count(filter).Should().Be(0);
                rows.DeleteMany(filter).Should().Be(0);
            }
        }

        /// <summary>Wrong keys anywhere in the primary key, also inside documents, with neighbours that look like them.</summary>
        [Fact]
        public void Ids_with_any_wrong_key_are_found_one_by_one()
        {
            using var local = new LocalZone("Europe/Moscow");
            using var file = new TempFile();
            DateTime At(int minute) => new DateTime(2014, 10, 25, 20, 0, 0, DateTimeKind.Utc).AddMinutes(minute);
            BsonDocument Id(DateTime date) => new BsonDocument { ["d"] = date, ["x"] = 1 };
            var ids = new List<(BsonValue Key, BsonValue Id)>
            {
                (At(60), At(0)), (At(61), At(61)), (At(62), At(122)), (At(200), At(200)),
                (Id(At(60)), Id(At(0))), (Id(At(61)), Id(At(61))), (Id(OldKey(DateTime.MaxValue, 3)), Id(DateTime.MaxValue))
            };
            CreatePending(file.Filename, x => { }, ids.Select((x, i) => (Row(x.Key, 0, i), Row(x.Id, 0, i))).ToArray());
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            for (var i = 0; i < ids.Count; i++)
            {
                rows.Update(Row(ids[i].Id, 1, i)).Should().BeTrue();
                rows.FindById(ids[i].Id)["n"].AsInt32.Should().Be(i);
            }
            rows.Count("$.t = 1").Should().Be(ids.Count);
            // these are only keys of other documents
            rows.Delete(At(60)).Should().BeFalse();
            rows.Update(Row(Id(At(60)), 2, 100)).Should().BeFalse();
            for (var i = 0; i < ids.Count; i++)
            {
                rows.Delete(ids[i].Id).Should().BeTrue();
                Numbers(rows.FindAll()).Should().Equal(Enumerable.Range(i + 1, ids.Count - i - 1));
            }
        }

        /// <summary>A damaged document keeps the file uncorrected, but only itself out of reach.</summary>
        [Fact]
        public void A_damaged_document_does_not_hide_others_with_dates()
        {
            using var file = new TempFile();
            DateTime At(int i) => new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i);
            BsonDocument Wide(int i) => new BsonDocument { ["_id"] = At(i), ["t"] = At(i), ["n"] = i, ["text"] = new string('x', 500) };
            CreateOutdated(file.Filename, 2, x => x.EnsureIndex("rows", RowsByT, "$.t", false), Enumerable.Range(1, 300).Select(i => (Wide(i), Wide(i))).ToArray());
            uint page;
            using (var engine = new LiteEngine(file.Filename))
                page = InTransaction(engine, x =>
                {
                    var snapshot = x.CreateSnapshot(LockMode.Read, "rows", false);
                    return new IndexService(snapshot, Collation.Binary, uint.MaxValue).Find(snapshot.CollectionPage.PK, At(250), false, Query.Ascending).DataBlock.PageID;
                });
            OrderedIndexFixtures.SetRevision(file.Filename, null, 2);
            var bytes = File.ReadAllBytes(file.Filename);
            bytes[page * Constants.PAGE_SIZE + 5000] ^= 1;
            File.WriteAllBytes(file.Filename, bytes);

            using var db = new LiteDatabase(file.Filename);
            OrderedIndexFixtures.Pending(db).Should().BeTrue();
            var rows = db.GetCollection("rows");
            rows.FindById(At(5))["n"].AsInt32.Should().Be(5);
            rows.Count("$.t = @0", At(5)).Should().Be(1);
            rows.Insert(Row(At(400), At(400), 400));
            rows.Update(Row(At(5), At(5), 6)).Should().BeTrue();
            rows.Delete(At(5)).Should().BeTrue();
        }

        [Fact]
        public void A_damaged_date_index_does_not_break_queries_that_do_not_need_it()
        {
            using var file = new TempFile();
            var rows = Enumerable.Range(1, 400).Select(i => (Row(i, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i), i), Row(i, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i), i))).ToArray();
            CreateOutdated(file.Filename, EnginePragmas.INDEX_ORDERED_VERSION, x => x.EnsureIndex("rows", RowsByT, "$.t", false), rows);
            uint page;
            using (var engine = new LiteEngine(file.Filename))
                page = InTransaction(engine, x => x.CreateSnapshot(LockMode.Read, "rows", false).CollectionPage.GetCollectionIndex(RowsByT).Tail.PageID);
            OrderedIndexFixtures.SetRevision(file.Filename, null, EnginePragmas.INDEX_ORDERED_VERSION);
            var bytes = File.ReadAllBytes(file.Filename);
            bytes[page * Constants.PAGE_SIZE + 5000] ^= 1;
            File.WriteAllBytes(file.Filename, bytes);

            using var db = new LiteDatabase(file.Filename);
            OrderedIndexFixtures.Pending(db).Should().BeTrue();
            db.Execute("SELECT { t: $.t } FROM rows WHERE $._id = 5").ToList().Should().HaveCount(1);
            db.Execute("SELECT { t: $.t, n: $.n } FROM rows").ToList().Should().HaveCount(400);
            db.Execute("SELECT $ FROM rows WHERE $._id = 5 AND $.t > 1").ToList().Should().HaveCount(1);
            // and where it would be used, documents are read instead
            db.GetCollection("rows").Count("$.t = @0", rows[199].Item1["t"]).Should().Be(1);
            db.GetCollection("rows").Update(Row(300, rows[299].Item1["t"], 5)).Should().BeTrue();
        }
    }
}
