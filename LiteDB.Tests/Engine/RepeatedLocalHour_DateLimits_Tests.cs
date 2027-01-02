using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>DateTime.MinValue and MaxValue mean "no date" in every zone, so a file can move between machines.</summary>
    public partial class RepeatedLocalHour_Tests
    {
        private static readonly DateTime[] _ends =
        {
            DateTime.MinValue, new DateTime(1, 1, 1, 3, 0, 0, DateTimeKind.Utc), new DateTime(1, 1, 1, 20, 0, 0, DateTimeKind.Utc),
            new DateTime(2020, 7, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(9999, 12, 31, 5, 0, 0, DateTimeKind.Utc), new DateTime(9999, 12, 31, 23, 30, 0, DateTimeKind.Utc), DateTime.MaxValue
        };

        /// <summary>The key under which an earlier revision stored a date of a machine with this UTC offset.</summary>
        private static DateTime OldKey(DateTime date, int offset) =>
            date == DateTime.MinValue ? offset < 0 ? DateTime.SpecifyKind(date, DateTimeKind.Utc).AddHours(-offset) : date :
            date == DateTime.MaxValue ? offset > 0 ? new DateTime(9999, 12, 31, 23, 59, 59, 999, DateTimeKind.Utc).AddHours(-offset) : date : date;

        private static BsonDocument EndRow(int id, DateTime date) => new BsonDocument
        {
            ["_id"] = id, ["t"] = date, ["doc"] = new BsonDocument { ["t"] = date }, ["list"] = new BsonArray { date },
            ["a_long_member_name_for_the_compact_format"] = 1, ["another_long_member_name_for_the_compact_format"] = 1
        };

        private static readonly string[] _endPaths = { "$.t", "$.doc", "$.list", "$.doc.t" };

        /// <summary>Writes the documents with the keys that an earlier revision gave them.</summary>
        private static void CreateOldEnds(string filename, string password, byte revision, bool computed, params (DateTime Date, int Offset)[] rows)
        {
            using (var engine = new LiteEngine(new EngineSettings { Filename = filename, Password = password }))
            {
                foreach (var path in _endPaths) engine.EnsureIndex("rows", path.Substring(2).Replace('.', '_'), BsonExpression.Create(path), true);
                engine.EnsureIndex("rows", "same", "$.another_long_member_name_for_the_compact_format", false);
                if (computed) engine.EnsureIndex("rows", "computed", "[$.t]", false);
                engine.Insert("rows", rows.Select((x, i) => EndRow(i, OldKey(x.Date, x.Offset))), BsonAutoId.Int32);
                for (var i = 0; i < rows.Length; i++) OrderedIndexFixtures.ReplaceDocument(engine, "rows", EndRow(i, rows[i].Date));
                engine.Checkpoint();
            }
            OrderedIndexFixtures.SetRevision(filename, password, revision);
        }

        /// <summary>Every query must see the dates in the order of <paramref name="expected"/>, by index or not.</summary>
        private static void AssertEnds(LiteDatabase db, DateTime[] expected, string plan)
        {
            var rows = db.GetCollection("rows");
            int[] Ids(IEnumerable<BsonDocument> found) => found.Select(x => x["_id"].AsInt32).ToArray();
            var all = Enumerable.Range(0, expected.Length).Where(i => i == 0 || expected[i] != expected[i - 1]).ToArray();

            foreach (var path in _endPaths)
            {
                BsonValue Key(DateTime date) => path == "$.doc" ? new BsonDocument { ["t"] = date } : path == "$.list" ? new BsonArray { date } : new BsonValue(date);
                foreach (var i in all)
                {
                    var same = Enumerable.Range(0, expected.Length).Where(x => expected[x] == expected[i]).ToArray();
                    var query = rows.Query().Where(BsonExpression.Create(path + " = @0", Key(expected[i])));
                    if (plan != null) query.GetPlan()["index"]["name"].AsString.Should().Be(plan == "" ? path.Substring(2).Replace('.', '_') : plan);
                    Ids(query.ToEnumerable()).Should().BeEquivalentTo(same, "{0} = {1:o}", path, expected[i]);
                    Ids(rows.Find(BsonExpression.Create(path + " < @0", Key(expected[i])))).Should().BeEquivalentTo(Enumerable.Range(0, same[0]), "{0} < {1:o}", path, expected[i]);
                    Ids(rows.Find(BsonExpression.Create(path + " >= @0", Key(expected[i])))).Should().BeEquivalentTo(Enumerable.Range(same[0], expected.Length - same[0]));
                }
                var ordered = Ids(rows.Query().OrderBy(path).ToEnumerable());
                ordered.Select(x => expected[x]).Should().Equal(expected, path);
                db.Execute("SELECT { c: COUNT(*) } FROM rows GROUP BY " + path).ToList().Should().HaveCount(all.Length);
            }
            var ends = db.Execute("SELECT { a: MIN(*.t), b: MAX(*.t) } FROM rows").Single();
            ends["a"].Should().Be(new BsonValue(expected.First()));
            ends["b"].Should().Be(new BsonValue(expected.Last()));
        }

        public static IEnumerable<object[]> OldEnds() =>
            from x in new[] { ("UTC", 2, null, 1), ("UTC", -5, Password, 1), ("America/New_York", 2, null, 2), ("Europe/Moscow", -5, null, 1), ("Europe/Vienna", 11, null, 2) }
            from computed in new[] { false, true }
            select new object[] { x.Item1, x.Item2, x.Item3, x.Item4, computed };

        [Theory]
        [MemberData(nameof(OldEnds))]
        public void Opening_an_earlier_revision_corrects_the_ends_of_the_range(string zone, int offset, string password, int revision, bool computed)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            CreateOldEnds(file.Filename, password, (byte)revision, computed, _ends.SelectPlain(x => (x, offset)).ToArray());
            var settings = new ConnectionString { Filename = file.Filename, Password = password };

            // it still opens for reading, and does not trust these keys
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password, ReadOnly = true }))
            {
                OrderedIndexFixtures.Pending(db).Should().BeTrue();
                AssertEnds(db, _ends, "_id");
                db.GetCollection("rows").Query().Where("$.another_long_member_name_for_the_compact_format = 1").GetPlan()["index"]["name"].AsString.Should().Be("same");
            }

            for (var open = 0; open < 2; open++)
            {
                using var db = new LiteDatabase(settings);
                OrderedIndexFixtures.Pending(db).Should().BeFalse();
                AssertEnds(db, _ends, "");
                var rows = db.GetCollection("rows");
                foreach (var date in _ends) rows.Invoking(x => x.Insert(EndRow(100, date))).Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
                rows.UpdateMany("{ n: 1 }", "1 = 1").Should().Be(_ends.Length);
            }
            OrderedIndexFixtures.Revision(file.Filename, password).Should().Be(EnginePragmas.INDEX_ORDER_VERSION);
        }

        /// <summary>Two machines could store "no date" twice in a unique index. The file must stay usable.</summary>
        [Fact]
        public void A_value_stored_twice_postpones_the_correction()
        {
            using var local = new LocalZone("Europe/Vienna");
            using var file = new TempFile();
            var dates = new[] { DateTime.MinValue, new DateTime(2020, 7, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.MaxValue, DateTime.MaxValue };
            CreateOldEnds(file.Filename, null, EnginePragmas.INDEX_ORDERED_VERSION, false, (dates[0], 0), (dates[1], 0), (dates[2], 1), (dates[3], 0));

            using (var db = new LiteDatabase(file.Filename))
            {
                OrderedIndexFixtures.Pending(db).Should().BeTrue();
                AssertEnds(db, dates, "_id");
                db.GetCollection("rows").Delete(3).Should().BeTrue();
            }
            using (var db = new LiteDatabase(file.Filename))
            {
                OrderedIndexFixtures.Pending(db).Should().BeFalse();
                AssertEnds(db, dates.Take(3).ToArray(), "");
            }
        }

        [Fact]
        public void A_file_and_its_json_can_move_between_zones()
        {
            using var file = new TempFile();
            var json = "";
            using (new LocalZone("Europe/Moscow"))
            using (var db = new LiteDatabase(file.Filename))
            {
                var rows = db.GetCollection("rows");
                foreach (var path in _endPaths) rows.EnsureIndex(path.Substring(2).Replace('.', '_'), path, true);
                rows.Insert(_ends.Select((x, i) => EndRow(i, x)));
                db.GetCollection("ids").Insert(_ends.Select((x, i) => new BsonDocument { ["_id"] = x, ["n"] = i }));
                json = JsonSerializer.Serialize(new BsonArray(_ends.Select(x => new BsonValue(x))));
            }

            foreach (var zone in new[] { "UTC", "America/New_York", "Europe/Vienna", "Australia/Lord_Howe", "Europe/Moscow" })
            {
                using var local = new LocalZone(zone);
                using var db = new LiteDatabase(file.Filename);
                AssertEnds(db, _ends, "");
                var ids = db.GetCollection("ids");
                ids.Query().OrderBy("_id").ToEnumerable().Select(x => x["n"].AsInt32).Should().Equal(Enumerable.Range(0, _ends.Length));
                for (var i = 0; i < _ends.Length; i++)
                {
                    ids.FindById(_ends[i])["n"].AsInt32.Should().Be(i);
                    ids.Update(new BsonDocument { ["_id"] = _ends[i], ["n"] = i }).Should().BeTrue();
                }
                BsonSerializer.Serialize(new BsonDocument { ["x"] = JsonSerializer.Deserialize(json) })
                    .Should().Equal(BsonSerializer.Serialize(new BsonDocument { ["x"] = new BsonArray(_ends.Select(x => new BsonValue(x))) }));
            }
        }

        /// <summary>Older versions wrote DateTime.MinValue as 05:00 in this zone. Only JSON can come from them.</summary>
        [Fact]
        public void A_query_does_not_take_the_first_local_time_for_no_date()
        {
            using var local = new LocalZone("UTC-5");
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            var date = new DateTime(1, 1, 1, 5, 0, 0, DateTimeKind.Utc);
            rows.Insert(new BsonDocument { ["_id"] = 1, ["t"] = DateTime.MinValue });
            rows.Insert(new BsonDocument { ["_id"] = 2, ["t"] = date });

            foreach (var index in new[] { false, true })
            {
                if (index) rows.EnsureIndex("t", "$.t", true);
                foreach (var value in new[] { rows.FindById(2)["t"], new BsonValue(date) })
                {
                    rows.Find(Query.EQ("t", value)).Select(x => x["_id"].AsInt32).Should().Equal(2);
                    rows.Find(Query.GTE("t", value)).Select(x => x["_id"].AsInt32).Should().Equal(2);
                }
                rows.Find(Query.EQ("t", DateTime.MinValue)).Select(x => x["_id"].AsInt32).Should().Equal(1);
            }

            JsonSerializer.Deserialize("{\"$date\":\"0001-01-01T05:00:00.0000000Z\"}").Should().Be(new BsonValue(DateTime.MinValue));
        }
    }
}
