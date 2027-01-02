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
    /// <summary>Files with date keys that earlier revisions took from local times, before and after the correction.</summary>
    public partial class RepeatedLocalHour_Tests
    {
        private const string RowsByT = "t";

        /// <summary>Stores <c>Document</c> under the keys that <c>Keys</c> has. Both have the same size.</summary>
        private static void CreateOutdated(string filename, byte revision, Action<LiteEngine> indexes, params (BsonDocument Keys, BsonDocument Document)[] rows)
        {
            using (var engine = new LiteEngine(filename))
            {
                indexes(engine);
                engine.Insert("rows", rows.Select(x => x.Keys), BsonAutoId.Int32);
                foreach (var row in rows) IndexMigrationStaleKeys_Tests.RewriteDocument(engine, "rows", row.Keys["_id"], row.Document);
                engine.Checkpoint();
            }
            OrderedIndexFixtures.SetRevision(filename, null, revision);
        }

        private static BsonDocument Row(BsonValue id, BsonValue t, int n) => new BsonDocument { ["_id"] = id, ["t"] = t, ["n"] = n };

        private static LiteDatabase OpenReadOnly(TempFile file) =>
            new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = true });

        private static int[] Numbers(IEnumerable<BsonDocument> rows) => rows.Select(x => x["n"].AsInt32).OrderBy(x => x).ToArray();

        [Theory]
        [InlineData(true, 1)]
        [InlineData(true, 2)]
        [InlineData(false, 1)]
        public void A_single_end_of_the_range_is_corrected(bool max, byte revision)
        {
            using var local = new LocalZone("UTC");
            foreach (var offset in max ? new[] { 1, 14 } : new[] { -1, -12 })
            {
                using var file = new TempFile();
                var end = max ? DateTime.MaxValue : DateTime.MinValue;
                CreateOutdated(file.Filename, revision, x => x.EnsureIndex("rows", RowsByT, "$.t", false), (Row(1, OldKey(end, offset), 1), Row(1, end, 1)));
                using (var db = OpenReadOnly(file)) db.GetCollection("rows").Count("$.t = @0", end).Should().Be(1);
                using (var db = new LiteDatabase(file.Filename)) CountByIndex(db.GetCollection("rows"), RowsByT, "$.t = @0", end).Should().Be(1);
            }
        }

        /// <summary>5.x could give an index the slot of the primary key, and 6.0 prereleases left it there.</summary>
        [Fact]
        public void An_index_in_the_slot_of_the_primary_key_is_corrected()
        {
            using var local = new LocalZone("UTC");
            using var file = new TempFile();
            CreateOutdated(file.Filename, 2, x => x.EnsureIndex("rows", RowsByT, "$.t", true),
                Enumerable.Range(1, 20).Select(i => (Row(i, i, i), Row(i, i, i)))
                    .Concat(new[] { (Row(21, OldKey(DateTime.MaxValue, 5), 21), Row(21, DateTime.MaxValue, 21)) }).ToArray());
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, ComputedIndexRebuildPostponed = true }))
                InTransaction(engine, transaction =>
                {
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, "rows", false);
                    var indexer = new IndexService(snapshot, Collation.Binary, uint.MaxValue);
                    var index = snapshot.CollectionPage.GetCollectionIndex(RowsByT);
                    foreach (var node in indexer.FindAll(index, Query.Ascending).ToArray()) node.SetSlot(0);
                    indexer.ChangeSlot(index, 0);
                    snapshot.CollectionPage.GetIndexesInPrimarySlot().Should().HaveCount(1);
                    return true;
                });

            for (var open = 0; open < 2; open++)
            {
                using var db = new LiteDatabase(file.Filename);
                OrderedIndexFixtures.Pending(db).Should().BeFalse();
                var rows = db.GetCollection("rows");
                CountByIndex(rows, RowsByT, "$.t = @0", DateTime.MaxValue).Should().Be(1);
                rows.Invoking(x => x.Insert(Row(22, DateTime.MaxValue, 22))).Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
                rows.Update(Row(21, 30, 21)).Should().BeTrue();
                CountByIndex(rows, RowsByT, "$.t = @0", DateTime.MaxValue).Should().Be(0);
                rows.Update(Row(21, DateTime.MaxValue, 21)).Should().BeTrue();
                rows.Delete(5 + open).Should().BeTrue();
                rows.Count("$.t = @0", 5 + open).Should().Be(0);
                rows.Count().Should().Be(20 - open);
            }
        }

        /// <summary>
        /// EnsureIndex of 6.0 prereleases gave both passes of a repeated hour the same key where .NET cannot tell them
        /// apart. All indexes of a document with a wrong key are in order afterwards, not only the one of MaxValue.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Wrong_keys_of_a_repeated_hour_are_corrected(bool maxValue)
        {
            using var local = new LocalZone("Europe/Moscow");
            using var file = new TempFile();
            DateTime At(int hour, int minute) => new DateTime(2014, 10, 25, hour, minute, 0, DateTimeKind.Utc);
            BsonDocument Two(int id, DateTime u, DateTime t) => new BsonDocument { ["_id"] = id, ["u"] = u, ["t"] = t, ["n"] = id };
            var other = maxValue ? DateTime.MaxValue : At(1, 0);
            CreateOutdated(file.Filename, EnginePragmas.INDEX_ORDERED_VERSION, x =>
                {
                    x.EnsureIndex("rows", "u", "$.u", true);
                    x.EnsureIndex("rows", RowsByT, "$.t", false);
                },
                (Two(1, At(21, 30), OldKey(other, 3)), Two(1, At(22, 30), other)),
                (Two(2, At(21, 40), At(2, 0)), Two(2, At(21, 40), At(2, 0))),
                (Two(3, At(22, 10), At(3, 0)), Two(3, At(22, 10), At(3, 0))));

            void Check(LiteDatabase db, string index)
            {
                var rows = db.GetCollection("rows");
                var query = rows.Query().Where("$.u = @0", At(22, 30));
                query.GetPlan()["index"]["name"].AsString.Should().Be(index);
                Numbers(query.ToEnumerable()).Should().Equal(1);
                Numbers(rows.Find(BsonExpression.Create("$.u BETWEEN @0 AND @1", At(21, 30), At(22, 10)))).Should().Equal(2, 3);
                rows.Query().OrderBy("$.u").ToList().Select(x => x["n"].AsInt32).Should().Equal(2, 3, 1);
            }

            using (var db = OpenReadOnly(file)) Check(db, "_id");
            using (var db = new LiteDatabase(file.Filename))
            {
                Check(db, "u");
                var rows = db.GetCollection("rows");
                rows.Invoking(x => x.Insert(Two(4, At(22, 30), other))).Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
                rows.Insert(Two(5, At(21, 30), other));
                rows.DeleteMany("$.u < @0", At(22, 0)).Should().Be(2);
                Numbers(rows.FindAll()).Should().Equal(1, 3);
            }
        }

        [Theory]
        [InlineData(2, "UTC")]
        [InlineData(-5, "UTC")]
        [InlineData(11, "America/New_York")]
        public void Dates_as_ids_are_found_before_and_after_the_correction(int offset, string zone)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            CreateOutdated(file.Filename, 2, x => x.EnsureIndex("rows", "n", "$.n", true),
                _ends.Select((x, i) => (Row(OldKey(x, offset), 1, i), Row(x, 1, i))).ToArray());

            void Check(LiteDatabase db, bool pending)
            {
                OrderedIndexFixtures.Pending(db).Should().Be(pending);
                var rows = db.GetCollection("rows");
                rows.Query().OrderBy("_id").ToEnumerable().Select(x => x["n"].AsInt32).Should().Equal(Enumerable.Range(0, _ends.Length));
                rows.Query().OrderByDescending("_id").Limit(1).Single()["n"].AsInt32.Should().Be(_ends.Length - 1);
                rows.Query().Select("$._id").ToList().Select(x => x["_id"]).Should().Contain(new BsonValue(DateTime.MaxValue));
                db.Execute("SELECT { c: COUNT(*) } FROM rows GROUP BY $._id").ToList().Should().HaveCount(_ends.Length);
                for (var i = 0; i < _ends.Length; i++) rows.FindById(_ends[i])["n"].AsInt32.Should().Be(i);
            }
            using (var db = OpenReadOnly(file)) Check(db, true);

            // a value stored twice elsewhere postpones the correction, and writes must still reach these rows
            using var pending = new TempFile();
            CreatePending(pending.Filename, x => x.EnsureIndex("rows", "n", "$.n", true),
                _ends.Select((x, i) => (Row(OldKey(x, offset), 1, i), Row(x, 1, i))).ToArray());
            using (var db = new LiteDatabase(pending.Filename))
            {
                Check(db, true);
                var rows = db.GetCollection("rows");
                rows.UpdateMany("{ m: 1 }", "1 = 1").Should().Be(_ends.Length);
                rows.Count("$.m = 1").Should().Be(_ends.Length);
                foreach (var x in _ends)
                {
                    rows.Invoking(y => y.Insert(Row(x, 100, 100))).Should().Throw<LiteException>().Where(y => y.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
                    rows.Upsert(rows.FindById(x)).Should().BeFalse();
                }
                db.GetCollection("refs").Insert(_ends.Select((x, i) => new BsonDocument { ["_id"] = i, ["r"] = new BsonDocument { ["$id"] = x, ["$ref"] = "rows" } }));
                db.GetCollection("refs").Query().Include("$.r").OrderBy("_id").ToList().Select(x => x["r"]["n"].AsInt32).Should().Equal(Enumerable.Range(0, _ends.Length));
                rows.Delete(_ends[0]).Should().BeTrue();
                rows.DeleteMany("$.n >= 5").Should().Be(2);
                Numbers(rows.FindAll()).Should().Equal(1, 2, 3, 4);
                db.GetCollection("twice").Delete(2).Should().BeTrue();
            }
            using (var db = new LiteDatabase(pending.Filename))
            {
                OrderedIndexFixtures.Pending(db).Should().BeFalse();
                Numbers(db.GetCollection("rows").Find(BsonExpression.Create("$._id > @0", DateTime.MinValue))).Should().Equal(1, 2, 3, 4);
            }
            using (var db = new LiteDatabase(file.Filename)) Check(db, false);
        }

        /// <summary>Two machines could give two documents the _id DateTime.MaxValue. Each must stay reachable.</summary>
        [Theory]
        [InlineData(3, 1)]
        [InlineData(3, -5)]
        [InlineData(-5, 3)]
        public void An_id_stored_twice_can_be_resolved(int first, int second)
        {
            using var local = new LocalZone("Europe/Vienna");
            foreach (var keep in new[] { 1, 2 })
            {
                using var file = new TempFile();
                CreateOutdated(file.Filename, 2, x => { },
                    (Row(OldKey(DateTime.MaxValue, first), 1, 1), Row(DateTime.MaxValue, 1, 1)),
                    (Row(OldKey(DateTime.MaxValue, second), 2, 2), Row(DateTime.MaxValue, 2, 2)),
                    (Row(3, 3, 3), Row(3, 3, 3)));
                using (var db = new LiteDatabase(file.Filename))
                {
                    OrderedIndexFixtures.Pending(db).Should().BeTrue();
                    var rows = db.GetCollection("rows");
                    Numbers(rows.FindAll()).Should().Equal(1, 2, 3);
                    // would write one document over the other
                    rows.Invoking(x => x.UpdateMany("{ m: 1 }", "$.n < 3")).Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
                    rows.DeleteMany("$.n = @0", 3 - keep).Should().Be(1);
                    Numbers(rows.FindAll()).Should().Equal(keep, 3);
                }
                using (var db = new LiteDatabase(file.Filename))
                {
                    OrderedIndexFixtures.Pending(db).Should().BeFalse();
                    db.GetCollection("rows").FindById(DateTime.MaxValue)["n"].AsInt32.Should().Be(keep);
                    db.GetCollection("rows").DeleteAll().Should().Be(2);
                }
            }
            using var both = new TempFile();
            CreateOutdated(both.Filename, 2, x => x.EnsureIndex("rows", "n", "0 - $.n", false),
                (Row(OldKey(DateTime.MaxValue, first), 1, 1), Row(DateTime.MaxValue, 1, 1)),
                (Row(OldKey(DateTime.MaxValue, second), 2, 2), Row(DateTime.MaxValue, 2, 2)));
            using (var db = new LiteDatabase(both.Filename))
            {
                db.GetCollection("rows").DeleteMany("$.n > 0").Should().Be(2);
                db.GetCollection("rows").Count().Should().Be(0);
            }
        }

        /// <summary>A file with a unique index in "twice" that holds DateTime.MaxValue twice, so that it stays uncorrected.</summary>
        private static void CreatePending(string filename, Action<LiteEngine> indexes, params (BsonDocument Keys, BsonDocument Document)[] rows) =>
            CreateOutdated(filename, 2, x =>
            {
                indexes(x);
                x.EnsureIndex("twice", RowsByT, "$.t", true);
                x.Insert("twice", new[] { Row(1, OldKey(DateTime.MaxValue, 5), 1), Row(2, DateTime.MaxValue, 2) }, BsonAutoId.Int32);
                IndexMigrationStaleKeys_Tests.RewriteDocument(x, "twice", 1, Row(1, DateTime.MaxValue, 1));
            }, rows);

        /// <summary>Another zone could sort MaxValue before dates of its last day although every key is right.</summary>
        [Fact]
        public void Right_keys_in_a_wrong_order_are_put_in_order()
        {
            using var local = new LocalZone("Europe/Vienna");
            using var file = new TempFile();
            var last = new DateTime(9999, 12, 31, 23, 30, 0, DateTimeKind.Utc);
            using (var engine = new LiteEngine(file.Filename))
            {
                engine.EnsureIndex("rows", RowsByT, "$.t", false);
                engine.Insert("rows", new[] { Row(1, DateTime.MaxValue, 1), Row(2, last, 2) }, BsonAutoId.Int32);
                InTransaction(engine, transaction =>
                {
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, "rows", false);
                    var indexer = new IndexService(snapshot, Collation.Binary, uint.MaxValue);
                    var nodes = indexer.FindAll(snapshot.CollectionPage.GetCollectionIndex(RowsByT), Query.Ascending).ToArray();
                    nodes.Should().HaveCount(2);
                    nodes[0].SetKeyOfSameLength(DateTime.MaxValue);
                    nodes[1].SetKeyOfSameLength(last);
                    var data = new DataService(snapshot, uint.MaxValue);
                    var blocks = nodes.Select(x => x.DataBlock).ToArray();
                    data.Update(snapshot.CollectionPage, blocks[0], Row(2, DateTime.MaxValue, 1));
                    data.Update(snapshot.CollectionPage, blocks[1], Row(1, last, 2));
                    return true;
                });
                engine.Checkpoint();
            }
            OrderedIndexFixtures.SetRevision(file.Filename, null, 2);

            using (var db = OpenReadOnly(file)) Check(db);
            using (var db = new LiteDatabase(file.Filename)) Check(db);

            void Check(LiteDatabase db)
            {
                var rows = db.GetCollection("rows");
                rows.Query().OrderBy("$.t").ToList().Select(x => x["n"].AsInt32).Should().Equal(2, 1);
                rows.Count("$.t < @0", DateTime.MaxValue).Should().Be(1);
                rows.Count("$.t > @0", last).Should().Be(1);
            }
        }

        /// <summary>
        /// 6.0 prereleases compared dates inside documents and arrays as local times: the keys of a repeated hour are
        /// right, but in a wrong order. No key is near an end of the range.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void Documents_with_dates_of_a_repeated_hour_are_put_in_order(byte revision)
        {
            using var local = new LocalZone("America/New_York");
            using var file = new TempFile();
            var dates = Enumerable.Range(0, 16).Select(i => new DateTime(2020, 11, 1, 4, 0, 0, DateTimeKind.Utc).AddMinutes(15 * i)).ToArray();
            BsonDocument Id(DateTime date) => new BsonDocument { ["d"] = date };
            BsonDocument Of(int i) => new BsonDocument { ["_id"] = Id(dates[i]), ["t"] = new BsonArray { dates[i] }, ["n"] = i };
            using (var engine = new LiteEngine(file.Filename))
            {
                engine.EnsureIndex("rows", RowsByT, "$.t", true);
                engine.Insert("rows", Enumerable.Range(0, dates.Length).Select(Of), BsonAutoId.Int32);
                InTransaction(engine, transaction =>
                {
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, "rows", false);
                    var indexer = new IndexService(snapshot, Collation.Binary, uint.MaxValue);
                    foreach (var name in new[] { "_id", RowsByT })
                        LinkInOrder(indexer, snapshot.CollectionPage.GetCollectionIndex(name), key =>
                            (key.IsArray ? key.AsArray[0] : key.AsDocument["d"]).AsDateTime.ToLocalTime().TimeOfDay.Ticks);
                    return true;
                });
                engine.Checkpoint();
            }
            OrderedIndexFixtures.SetRevision(file.Filename, null, revision);

            using (var db = OpenReadOnly(file)) Check(db, true);
            using (var db = new LiteDatabase(file.Filename))
            {
                Check(db, false);
                foreach (var i in Enumerable.Range(0, dates.Length))
                    db.GetCollection("rows").Invoking(x => x.Insert(Of(i))).Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
            }

            void Check(LiteDatabase db, bool pending)
            {
                OrderedIndexFixtures.Pending(db).Should().Be(pending);
                var rows = db.GetCollection("rows");
                rows.Query().OrderBy("$.t").ToList().Select(x => x["n"].AsInt32).Should().Equal(Enumerable.Range(0, dates.Length));
                rows.Query().OrderBy("$._id").ToList().Select(x => x["n"].AsInt32).Should().Equal(Enumerable.Range(0, dates.Length));
                for (var i = 0; i < dates.Length; i++)
                {
                    rows.FindById(Id(dates[i]))["n"].AsInt32.Should().Be(i);
                    rows.Count("$.t = [@0]", dates[i]).Should().Be(1);
                    rows.Count("$.t < [@0]", dates[i]).Should().Be(i);
                }
            }
        }

        /// <summary>Changes only the order of the nodes, on every level.</summary>
        private static void LinkInOrder(IndexService indexer, CollectionIndex index, Func<BsonValue, long> order)
        {
            var nodes = indexer.FindAll(index, Query.Ascending).ToArray().OrderBy(x => order(x.Key)).ToArray();
            for (byte level = 0; level < Constants.MAX_LEVEL_LENGTH; level++)
            {
                var previous = indexer.GetNode(index.Head);
                foreach (var node in nodes.Where(x => x.Levels > level).Concat(new[] { indexer.GetNode(index.Tail) }))
                {
                    previous.SetNext(level, node.Position);
                    node.SetPrev(level, previous.Position);
                    previous = node;
                }
            }
        }

        private static T InTransaction<T>(LiteEngine engine, Func<TransactionService, T> action) =>
            (T)typeof(LiteEngine).GetMethod("AutoTransaction", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .MakeGenericMethod(typeof(T)).Invoke(engine, new object[] { action });

        [Theory]
        [InlineData(null, 1)]
        [InlineData(null, 2)]
        [InlineData(Password, 1)]
        public void Losing_power_during_the_correction_loses_nothing(string password, byte revision)
        {
            using var local = new LocalZone("Europe/Vienna");
            using var file = new TempFile();
            CreateOldEnds(file.Filename, password, revision, true, _ends.SelectPlain(x => (x, 11)).ToArray());

            void Correct(IndexMigrationCrashDevice device)
            {
                using var db = new LiteDatabase(new LiteEngine(ComputedIndexMigrationFaults_Tests.Settings(device.Data, device.Log, password)));
                OrderedIndexFixtures.Pending(db).Should().BeFalse();
                AssertEnds(db, _ends, "");
                device.Stage = "checkpoint";
                db.Checkpoint();
                device.Armed = false;
            }

            using var first = new IndexMigrationCrashDevice(File.ReadAllBytes(file.Filename), Array.Empty<byte>());
            Correct(first);
            first.Events.Should().Contain(new[] { "migration:log.torn-write", "checkpoint:data.torn-write" });
            foreach (var image in first.Images)
            {
                using var recovery = new IndexMigrationCrashDevice(image.Data, image.Log) { FirstEventOnly = true };
                Correct(recovery);
                foreach (var lost in recovery.Images)
                {
                    using var again = new IndexMigrationCrashDevice(lost.Data, lost.Log) { Armed = false };
                    Correct(again);
                }
            }
        }
    }
}
