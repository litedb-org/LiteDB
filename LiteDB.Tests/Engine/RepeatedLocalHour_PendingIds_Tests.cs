using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Regressions;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>Documents found by _id in a file whose primary key is outdated, damaged or in a wrong order.</summary>
    public partial class RepeatedLocalHour_Tests
    {
        /// <summary>A file that cannot be corrected yet, whose primary key has right keys in the given order.</summary>
        private static void CreateUnordered(string filename, BsonValue[] ids, Func<BsonValue, long> order)
        {
            CreatePending(filename, x =>
            {
                x.Insert("rows", ids.Select((id, i) => Row(id, 0, i)), BsonAutoId.Int32);
                InTransaction(x, transaction =>
                {
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, "rows", false);
                    LinkInOrder(new IndexService(snapshot, Collation.Binary, uint.MaxValue), snapshot.CollectionPage.PK, order);
                    return true;
                });
            });
        }

        private static void UseEveryId(string filename, BsonValue[] ids)
        {
            using var db = new LiteDatabase(filename);
            OrderedIndexFixtures.Pending(db).Should().BeTrue();
            var rows = db.GetCollection("rows");
            for (var i = 0; i < ids.Length; i++)
            {
                rows.Update(Row(ids[i], 1, i)).Should().BeTrue();
                rows.Invoking(x => x.Insert(Row(ids[i], 1, i))).Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
            }
            rows.Count("$.t = 1").Should().Be(ids.Length);
            foreach (var id in ids)
            {
                rows.FindById(id)["_id"].Should().Be(id);
                if (id.IsDateTime) rows.Query().Where("$._id = @0", id).Select("$._id").Single()["_id"].Should().Be(id);
                rows.Query().Where(BsonExpression.Create("$._id = @0", new[] { id })).Select("{ id: $._id }").Single()["id"].Should().Be(id);
            }
            for (var i = 0; i < ids.Length; i++) rows.Delete(ids[i]).Should().BeTrue();
            rows.Count().Should().Be(0);
        }

        [Fact]
        public void Ids_with_dates_inside_are_found_in_a_wrong_order()
        {
            using var local = new LocalZone("America/New_York");
            using var file = new TempFile();
            var ids = Enumerable.Range(0, 16).Select(i => (BsonValue)new BsonDocument
                { ["d"] = new DateTime(2020, 11, 1, 4, 0, 0, DateTimeKind.Utc).AddMinutes(15 * i) }).ToArray();
            CreateUnordered(file.Filename, ids, x => x["d"].AsDateTime.ToLocalTime().TimeOfDay.Ticks);
            UseEveryId(file.Filename, ids);
        }

        [Fact]
        public void An_id_of_any_depth_does_not_end_the_process()
        {
            using var local = new LocalZone("America/New_York");
            using var file = new TempFile();
            CreatePending(file.Filename, x => x.Insert("rows", new[] { Row(1, 0, 1) }, BsonAutoId.Int32));

            BsonValue id = new BsonDocument { ["d"] = new DateTime(2020, 11, 1, 5, 30, 0, DateTimeKind.Utc) };
            for (var i = 0; i < 50_000; i++) id = new BsonArray { id };
            IndexDateKeys.HasDate(id).Should().BeTrue();

            using var db = new LiteDatabase(file.Filename);
            OrderedIndexFixtures.Pending(db).Should().BeTrue();
            db.GetCollection("rows").Delete(id).Should().BeFalse();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Dates_near_an_end_of_the_range_are_found_in_a_wrong_order(bool max)
        {
            using var local = new LocalZone("UTC");
            using var file = new TempFile();
            var end = new BsonValue(max ? DateTime.MaxValue : DateTime.MinValue);
            var near = max ? new DateTime(9999, 12, 31, 20, 0, 0, DateTimeKind.Utc) : new DateTime(1, 1, 1, 1, 0, 0, DateTimeKind.Utc);
            var ids = Enumerable.Range(0, 16).Select(i => (BsonValue)near.AddMinutes(10 * i)).Concat(new[] { end }).ToArray();
            CreateUnordered(file.Filename, ids, x => x == end ? max ? 0 : long.MaxValue : x.AsDateTime.Ticks);
            UseEveryId(file.Filename, ids);
        }

        /// <summary>
        /// Two documents with the same _id can become neighbours, with right keys in a right order. The file must not count as
        /// corrected: an update would write one of them over the other.
        /// </summary>
        [Fact]
        public void An_id_stored_twice_is_a_fault_also_between_neighbours()
        {
            using var local = new LocalZone("UTC");
            using var file = new TempFile();
            BsonDocument Id(int day) => new BsonDocument { ["d"] = new DateTime(2020, 1, day, 0, 0, 0, DateTimeKind.Utc) };
            CreateOutdated(file.Filename, 2, x => { }, (Row(Id(1), 1, 1), Row(Id(1), 1, 1)), (Row(Id(2), 2, 2), Row(Id(1), 2, 2)), (Row(Id(3), 3, 3), Row(Id(3), 3, 3)));
            using (var engine = new LiteEngine(file.Filename))
            {
                InTransaction(engine, transaction =>
                {
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, "rows", false);
                    var indexer = new IndexService(snapshot, Collation.Binary, uint.MaxValue);
                    indexer.Find(snapshot.CollectionPage.PK, Id(2), false, Query.Ascending).SetKeyOfSameLength(Id(1));
                    return true;
                });
                engine.Checkpoint();
            }
            for (var open = 0; open < 2; open++)
            {
                using var db = new LiteDatabase(file.Filename);
                OrderedIndexFixtures.Pending(db).Should().BeTrue();
                var rows = db.GetCollection("rows");
                rows.Invoking(x => x.UpdateMany("{ m: 1 }", "1 = 1")).Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
                Numbers(rows.FindAll()).Should().Equal(1, 2, 3);
                Numbers(rows.Find(BsonExpression.Create("$._id = @0", new BsonValue[] { Id(1) }))).Should().Equal(1, 2);
                Numbers(rows.Find(Query.In("_id", Id(3), Id(1)))).Should().Equal(1, 2, 3);
                if (open == 1) rows.DeleteMany("$.n = 1").Should().Be(1);
            }
            using (var db = new LiteDatabase(file.Filename))
            {
                OrderedIndexFixtures.Pending(db).Should().BeFalse();
                Numbers(db.GetCollection("rows").FindAll()).Should().Equal(2, 3);
            }
        }

        /// <summary>The condition decides between two documents as it did in the query.</summary>
        [Theory]
        [InlineData("SUBSTRING('abc', $.p) = 'abc' AND $.n = 2", 1)] // fails for the document that the index on n leaves out
        [InlineData("HOUR($.u) = 11", 1)]
        [InlineData("HOUR($.u) = 8", 2)]
        [InlineData("$.n = 1", 2)]
        public void The_condition_chooses_between_documents_with_the_same_id(string condition, int left)
        {
            using var local = new LocalZone("Europe/Moscow");
            using var file = new TempFile();
            BsonDocument Of(DateTime id, int n, int p, int hour) => new BsonDocument
                { ["_id"] = id, ["n"] = n, ["p"] = p, ["u"] = new DateTime(2020, 1, 1, hour, 0, 0, DateTimeKind.Utc) };
            CreateOutdated(file.Filename, 2, x => x.EnsureIndex("rows", "n", "$.n", false),
                (Of(OldKey(DateTime.MaxValue, 3), 1, 99, 5), Of(DateTime.MaxValue, 1, 99, 5)),
                (Of(OldKey(DateTime.MaxValue, 1), 2, 0, 8), Of(DateTime.MaxValue, 2, 0, 8)));
            using var db = new LiteDatabase(file.Filename);
            OrderedIndexFixtures.Pending(db).Should().BeTrue();
            db.GetCollection("rows").DeleteMany(condition).Should().Be(1);
            Numbers(db.GetCollection("rows").FindAll()).Should().Equal(left);
        }

        private static DateTime Minute(int i) => new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i);

        [Fact]
        public void A_damaged_page_of_the_primary_key_does_not_hide_the_others()
        {
            using var file = new TempFile();
            CreatePending(file.Filename, x => { }, new[] { (Row(OldKey(DateTime.MinValue, -3), 0, 0), Row(DateTime.MinValue, 0, 0)) }
                .Concat(Enumerable.Range(1, 4000).Select(i => (Row(Minute(i), 0, i), Row(Minute(i), 0, i)))).ToArray());
            uint page;
            using (var engine = new LiteEngine(file.Filename))
                page = InTransaction(engine, x =>
                {
                    var snapshot = x.CreateSnapshot(LockMode.Read, "rows", false);
                    var pk = snapshot.CollectionPage.PK;
                    var indexer = new IndexService(snapshot, Collation.Binary, uint.MaxValue);
                    var nodes = indexer.FindAll(pk, Query.Ascending).ToArray();
                    // the pages that a search for one of the first rows can read
                    var needed = nodes.Take(8).Concat(new[] { indexer.GetNode(pk.Head) })
                        .SelectMany(n => Enumerable.Range(0, n.Levels).Select(level => n.Next[level].PageID).Concat(new[] { n.Position.PageID })).ToArray();
                    // and not the last one, which has room for an insert
                    var others = nodes.Select(n => n.Position.PageID).Except(needed).Except(new[] { pk.Tail.PageID }).ToArray();
                    return others[others.Length / 2];
                });
            OrderedIndexFixtures.SetRevision(file.Filename, null, 2);
            var bytes = File.ReadAllBytes(file.Filename);
            bytes[page * Constants.PAGE_SIZE + 5000] ^= 1;
            File.WriteAllBytes(file.Filename, bytes);

            using var db = new LiteDatabase(file.Filename);
            OrderedIndexFixtures.Pending(db).Should().BeTrue();
            db.GetCollection("rows").Update(Row(Minute(6), 1, 6)).Should().BeTrue();
            db.GetCollection("rows").FindById(Minute(5))["n"].AsInt32.Should().Be(5);

            // nobody knows which dates have a wrong key, so a new _id with a date could be a second one
            var rows = db.GetCollection("rows");
            foreach (var id in new BsonValue[] { DateTime.MinValue, new BsonDocument { ["d"] = DateTime.MinValue } })
            {
                rows.Invoking(x => x.Insert(Row(id, 1, 0))).Should().Throw<LiteException>().WithMessage("*primary key*damaged*");
                rows.Invoking(x => x.Upsert(Row(id, 1, 0))).Should().Throw<LiteException>().WithMessage("*primary key*damaged*");
            }
            rows.Invoking(x => x.Insert(Row(Minute(5), 1, 0))).Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
            rows.Upsert(Row(Minute(4), 1, 4)).Should().BeFalse();
            db.GetCollection("other").Insert(Row(DateTime.MinValue, 1, 0));
        }

        /// <summary>The primary key of a new collection can begin where the damaged one of a dropped collection began.</summary>
        [Fact]
        public void A_new_collection_can_use_the_pages_of_a_damaged_primary_key()
        {
            using var file = new TempFile();
            CreatePending(file.Filename, x => { }, Enumerable.Range(1, 9).Select(i => (Row(Minute(i), 0, i), Row(Minute(i), 0, i))).ToArray());
            using (var engine = new LiteEngine(file.Filename))
                InTransaction(engine, x =>
                {
                    // a seek goes round in circles, but the chain of all nodes is whole
                    var snapshot = x.CreateSnapshot(LockMode.Write, "rows", false);
                    var head = new IndexService(snapshot, Collation.Binary, uint.MaxValue).GetNode(snapshot.CollectionPage.PK.Head);
                    for (byte level = 1; level < head.Levels; level++) head.SetNext(level, head.Position);
                    return true;
                });
            OrderedIndexFixtures.SetRevision(file.Filename, null, 2);

            using var db = new LiteDatabase(file.Filename);
            OrderedIndexFixtures.Pending(db).Should().BeTrue();
            db.DropCollection("rows").Should().BeTrue();
            foreach (var name in new[] { "a", "b", "c", "d" })
            {
                db.GetCollection(name).Insert(Enumerable.Range(1, 9).Select(i => Row(Minute(i), 0, i))).Should().Be(9);
                db.GetCollection(name).FindById(Minute(5))["n"].AsInt32.Should().Be(5);
            }
        }

        /// <summary>Wrong contents under a right checksum, which the decoder refuses.</summary>
        [Fact]
        public void An_undecodable_document_does_not_hide_the_others()
        {
            using var file = new TempFile();
            BsonDocument Text(int i) => new BsonDocument { ["_id"] = Minute(i), ["t"] = Minute(i), ["n"] = i, ["s"] = "abc" };
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, CompactStorage = CompactStorageMode.Legacy }))
            {
                engine.EnsureIndex("rows", RowsByT, "$.t", false);
                engine.Insert("rows", Enumerable.Range(1, 20).Select(Text), BsonAutoId.Int32);
                engine.Insert("rows", new[] { Row(OldKey(DateTime.MaxValue, 3), 1, 99), Row(7, 1, 100) }, BsonAutoId.Int32);
                IndexMigrationStaleKeys_Tests.RewriteDocument(engine, "rows", OldKey(DateTime.MaxValue, 3), Row(DateTime.MaxValue, 1, 99));
                InTransaction(engine, transaction =>
                {
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, "rows", false);
                    var node = new IndexService(snapshot, Collation.Binary, uint.MaxValue).Find(snapshot.CollectionPage.PK, Minute(5), false, Query.Ascending);
                    var dataPage = snapshot.GetPage<DataPage>(node.DataBlock.PageID);
                    var block = dataPage.GetBlock(node.DataBlock.Index);
                    block.Buffer[6] = 0xFF; // in the name of the first field
                    dataPage.IsDirty = true;
                    return true;
                });
                engine.Checkpoint();
            }
            OrderedIndexFixtures.SetRevision(file.Filename, null, 2);

            using var db = new LiteDatabase(file.Filename);
            OrderedIndexFixtures.Pending(db).Should().BeTrue();
            var rows = db.GetCollection("rows");
            rows.Count("$.t = @0", Minute(7)).Should().Be(1);
            rows.FindById(Minute(8))["n"].AsInt32.Should().Be(8);
            rows.FindById(DateTime.MaxValue)["n"].AsInt32.Should().Be(99);
            rows.FindById(7)["n"].AsInt32.Should().Be(100);
            rows.Find(Query.In("_id", 7, 8)).Should().HaveCount(1);
            Numbers(rows.Find(Query.In("_id", DateTime.MaxValue, 7, Minute(8), DateTime.MaxValue, BsonValue.MinValue, BsonValue.MaxValue)))
                .Should().Equal(8, 99, 100);
            rows.Query().Where(Query.In("_id", DateTime.MaxValue, Minute(8))).OrderByDescending("$._id").ToEnumerable()
                .Select(x => x["n"].AsInt32).Should().Equal(99, 8);
            Numbers(rows.Find(BsonExpression.Create("$._id = @0 OR $._id = @1", DateTime.MaxValue, Minute(8)))).Should().Equal(8, 99);
            rows.Update(Row(DateTime.MaxValue, 2, 99)).Should().BeTrue();
            rows.Update(Text(9)).Should().BeTrue();
            rows.Insert(Text(30));
            rows.Delete(Minute(10)).Should().BeTrue();
            rows.Delete(Minute(5)).Should().BeTrue();
            Numbers(rows.FindAll()).Should().Equal(Enumerable.Range(1, 20).Except(new[] { 5, 10 }).Concat(new[] { 30, 99, 100 }));
        }
    }
}
