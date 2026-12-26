using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Without UtcDate, documents carry local dates, and two instants can have the same local time. Commands that find,
    /// change, copy or delete documents must still tell them apart and leave every date they do not change alone.
    /// </summary>
    public partial class RepeatedLocalHour_Tests
    {
        public static IEnumerable<object[]> ZoneModeAndKind() =>
            from x in ZoneAndMode()
            from utcDate in new[] { false, true }
            select x.Concat(new object[] { utcDate }).ToArray();

        private static BsonDocument DateRow(DateTime instant, int i) => new BsonDocument
        {
            ["_id"] = instant,
            ["n"] = i,
            ["t"] = instant,
            ["nested"] = new BsonDocument { ["t"] = instant },
            ["list"] = new BsonArray { instant, new BsonDocument { ["t"] = instant } },
            // names that make the compact format worth it
            ["a_long_member_name_for_the_compact_format"] = instant,
            ["another_long_member_name_for_the_compact_format"] = i
        };

        /// <summary>The default storage mode writes these documents in the compact format, which has its own reader and writer.</summary>
        private static void AssertCompact(LiteDatabase db, string filename)
        {
            db.Checkpoint();
            CompactDocuments(filename).Should().BeGreaterThan(_instants.Length / 2);
        }

        private static void FillDates(LiteDatabase db, bool utcDate)
        {
            db.UtcDate = utcDate;
            var rows = db.GetCollection("dates");
            rows.EnsureIndex("nested", "$.nested.t", true);
            rows.EnsureIndex("list", "$.list[*].t");
            rows.Insert(_instants.Select(DateRow));
        }

        /// <summary>Compares the stored bytes of the whole collection, and every index, with the documents it should hold.</summary>
        private static void AssertDates(LiteDatabase db, string collection, IEnumerable<BsonDocument> expected)
        {
            var utcDate = db.UtcDate;
            db.UtcDate = true;
            var rows = db.GetCollection(collection);
            var all = expected.ToList();

            Bytes(rows.FindAll()).Should().Equal(Bytes(all));
            if (collection == "dates")
            {
                // Shared mode opens the engine for every call. A transaction keeps it open.
                db.BeginTrans().Should().BeTrue();
                foreach (var row in all)
                {
                    FindDates(rows, "nested", "$.nested.t = @0", row["nested"]["t"]).Should().Equal(row["n"].AsInt32);
                    FindDates(rows, "list", "$.list[*].t ANY = @0", row["list"][1]["t"]).Should().Equal(row["n"].AsInt32);
                    rows.FindById(row["_id"])["n"].AsInt32.Should().Be(row["n"].AsInt32);
                }
                db.Commit().Should().BeTrue();
            }
            db.UtcDate = utcDate;
        }

        private static int[] FindDates(ILiteCollection<BsonDocument> rows, string index, string predicate, BsonValue value)
        {
            var query = rows.Query().Where(BsonExpression.Create(predicate, value));
            query.GetPlan()["index"]["name"].AsString.Should().Be(index);
            return query.ToEnumerable().Select(x => x["n"].AsInt32).ToArray();
        }

        [Theory]
        [MemberData(nameof(ZoneModeAndKind))]
        public void Delete_many_removes_only_the_matching_documents(string zone, string password, ConnectionType connection, bool utcDate)
        {
            using var local = new LocalZone(zone);

            // every date meets every condition; one round is enough for a file
            var rounds = password == null && connection == ConnectionType.Direct ? utcDate ? 2 : 8 : 1;
            for (var round = 0; round < rounds; round++) DeleteEveryDate(password, connection, utcDate, round);
        }

        private static void DeleteEveryDate(string password, ConnectionType connection, bool utcDate, int round)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = round > 0 ? ":memory:" : file.Filename, Password = password, Connection = connection });
            FillDates(db, utcDate);
            if (password == null && round == 0) AssertCompact(db, file.Filename);
            var rows = db.GetCollection("dates");
            var expected = _instants.Select(DateRow).ToList();

            void Deleted(int i, int count)
            {
                count.Should().Be(1, "only {0:u} matches", _instants[i]);
                expected.RemoveAll(x => x["n"].AsInt32 == i);
                rows.Query().Select("{ n }").ToEnumerable().Select(x => x["n"]).Should().Equal(expected.Select(x => x["n"]));
                if (i % 24 == 0) AssertDates(db, "dates", expected);
            }

            // by another field, by a date without an index, by a date in a list, by _id with a second condition, and by an index on a date
            for (var i = 0; i < _instants.Length; i++)
            {
                var instant = new BsonValue(_instants[i]);
                switch ((i + round) % 8)
                {
                    case 0: Deleted(i, rows.DeleteMany("$.n = " + i)); break;
                    case 1: Deleted(i, rows.DeleteMany("$.t = @0", instant)); break;
                    case 2: Deleted(i, rows.DeleteMany("$.list[0] = @0", instant)); break;
                    case 3: Deleted(i, rows.DeleteMany("$._id = @0 AND $.n >= 0", instant)); break;
                    case 4: Deleted(i, rows.DeleteMany("$.nested.t = @0", instant)); break;
                    case 5: Deleted(i, db.Execute("DELETE dates WHERE t = @0 OR n = -1", instant).Single().AsInt32); break;
                    // these write the date into the text of the query
                    case 6: Deleted(i, rows.DeleteMany(Query.EQ("_id", instant))); break;
                    case 7: Deleted(i, rows.DeleteMany(Query.And(Query.EQ("t", instant), Query.GTE("n", 0)))); break;
                }
            }

            rows.Count().Should().Be(0);
        }

        [Theory]
        [MemberData(nameof(ZoneModeAndKind))]
        public void Update_many_changes_nothing_but_the_field(string zone, string password, ConnectionType connection, bool utcDate)
        {
            using var local = new LocalZone(zone);

            var rounds = password == null && connection == ConnectionType.Direct && !utcDate ? 3 : 1;
            for (var round = 0; round < rounds; round++) UpdateEveryDate(password, connection, utcDate, round);
        }

        private static void UpdateEveryDate(string password, ConnectionType connection, bool utcDate, int round)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = round > 0 ? ":memory:" : file.Filename, Password = password, Connection = connection });
            FillDates(db, utcDate);
            var rows = db.GetCollection("dates");
            var expected = _instants.Select(DateRow).ToList();

            for (var i = 0; i < _instants.Length; i++)
            {
                var instant = new BsonValue(_instants[i]);
                var count =
                    (i + round) % 3 == 0 ? rows.UpdateMany("{ n: n + 1000 }", "$.n = " + i) :
                    (i + round) % 3 == 1 ? rows.UpdateMany("{ n: n + 1000 }", BsonExpression.Create("$.t = @0", instant)) :
                    db.Execute("UPDATE dates SET n = n + 1000 WHERE t = @0", instant).Single().AsInt32;
                count.Should().Be(1, "only {0:u} matches", _instants[i]);
                expected[i]["n"] = i + 1000;
            }
            AssertDates(db, "dates", expected);
            if (password == null && round == 0) AssertCompact(db, file.Filename);

            // a date can also move to another field
            rows.UpdateMany("{ t: null, nested: { t: $.t }, copy: DATETIME($.t) }", "1 = 1").Should().Be(_instants.Length);
            foreach (var row in expected)
            {
                row["copy"] = row["t"];
                row["t"] = BsonValue.Null;
            }
            AssertDates(db, "dates", expected);
        }

        /// <summary>The caller gets local dates, and can still write the document back to where it came from.</summary>
        [Theory]
        [MemberData(nameof(ZoneModeAndKind))]
        public void A_document_that_was_read_can_be_written_back(string zone, string password, ConnectionType connection, bool utcDate)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password, Connection = connection });
            FillDates(db, utcDate);
            var rows = db.GetCollection("dates");
            var expected = _instants.Select(DateRow).ToList();
            var i = 0;

            foreach (var row in rows.FindAll().ToList())
            {
                row["t"].AsDateTime.Kind.Should().Be(utcDate ? DateTimeKind.Utc : DateTimeKind.Local);
                row["t"].AsDateTime.Should().Be(utcDate ? _instants[i] : _instants[i].ToLocalTime());
                row["n"] = i + 1000;
                expected[i++]["n"] = row["n"];
                if (i % 3 == 0) rows.Update(row).Should().BeTrue();
                else if (i % 3 == 1) rows.Update(row["_id"], row).Should().BeTrue();
                else rows.Upsert(row).Should().BeFalse("it exists");
            }
            AssertDates(db, "dates", expected);

            foreach (var row in rows.FindAll().ToList().Take(connection == ConnectionType.Direct ? _instants.Length : 24))
            {
                rows.FindById(row["_id"])["n"].Should().Be(row["n"]);
                rows.Delete(row["_id"]).Should().BeTrue();
                expected.RemoveAt(0);
                rows.Query().Select("{ n }").ToEnumerable().Select(x => x["n"]).Should().Equal(expected.Select(x => x["n"]));
            }
        }

        [Theory]
        [MemberData(nameof(ZoneModeAndKind))]
        public void Select_into_copies_every_date(string zone, string password, ConnectionType connection, bool utcDate)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password, Connection = connection });
            FillDates(db, utcDate);
            var expected = _instants.Select(DateRow).ToList();

            db.Execute("SELECT $ INTO whole FROM dates").Single().AsInt32.Should().Be(_instants.Length);
            AssertDates(db, "whole", expected);
            // by borrowed values, from the index alone, and sorted
            db.Execute("SELECT { _id, t: $.t } INTO parts FROM dates").Single().AsInt32.Should().Be(_instants.Length);
            AssertDates(db, "parts", expected.Select(x => new BsonDocument { ["_id"] = x["_id"], ["t"] = x["t"] }));
            db.Execute("SELECT { _id } INTO keys FROM dates").Single().AsInt32.Should().Be(_instants.Length);
            AssertDates(db, "keys", expected.Select(x => new BsonDocument { ["_id"] = x["_id"] }));
            db.Execute("SELECT { _id: $.n, u: TO_UTC($.t), l: TO_LOCAL($.t) } INTO kinds FROM dates ORDER BY t").Single().AsInt32.Should().Be(_instants.Length);
            AssertDates(db, "kinds", expected.Select(x => new BsonDocument { ["_id"] = x["n"], ["u"] = x["t"], ["l"] = x["t"] }));

            using var json = new TempFile();
            db.Execute("SELECT $ INTO $file('" + json.Filename.Replace('\\', '/') + ".json') FROM dates").Single().AsInt32.Should().Be(_instants.Length);
            db.Execute("SELECT $ INTO imported FROM $file('" + json.Filename.Replace('\\', '/') + ".json')").Single().AsInt32.Should().Be(_instants.Length);
            System.IO.File.Delete(json.Filename + ".json");
            AssertDates(db, "imported", expected);
        }

        /// <summary>The expected results come from UTC ticks, not from the comparison under test.</summary>
        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Queries_without_an_index_tell_every_instant_apart(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            // not in order, so that ORDER BY has work to do
            rows.Insert(Enumerable.Range(0, _instants.Length).Select(i => (i * 37) % _instants.Length)
                .Select((i, position) => new BsonDocument { ["_id"] = position, ["n"] = i, ["t"] = _instants[i], ["list"] = new BsonArray { _instants[i] } }));
            var all = Enumerable.Range(0, _instants.Length).ToArray();
            int[] Find(string predicate, params BsonValue[] args) => rows.Find(BsonExpression.Create(predicate, args)).Select(x => x["n"].AsInt32).OrderBy(x => x).ToArray();

            foreach (var i in all)
            {
                var instant = new BsonValue(_instants[i]);
                Find("$.t = @0", instant).Should().Equal(i);
                Find("$.t != @0", instant).Should().Equal(all.Where(x => x != i));
                Find("$.t < @0", instant).Should().Equal(all.Where(x => x < i));
                Find("$.t >= @0", instant).Should().Equal(all.Where(x => x >= i));
                Find("$.t BETWEEN @0 AND @0", instant).Should().Equal(i);
                Find("$.t IN @0", new BsonArray { instant }).Should().Equal(i);
                Find("$.list[*] ANY = @0", instant).Should().Equal(i);
                Find("$.list = @0", new BsonArray { instant }).Should().Equal(i);
                Find("COALESCE($.t, 1) = @0", instant).Should().Equal(i);
            }

            rows.Query().OrderBy("$.t").ToEnumerable().Select(x => x["n"].AsInt32).Should().Equal(all);
            rows.Query().OrderByDescending("$.t").Limit(5).ToEnumerable().Select(x => x["n"].AsInt32).Should().Equal(Enumerable.Reverse(all).Take(5));
            rows.Query().OrderBy("[$.t]").ToEnumerable().Select(x => x["n"].AsInt32).Should().Equal(all);

            var groups = db.Execute("SELECT { t: @key, c: COUNT(*) } FROM rows GROUP BY $.t").ToList();
            groups.Select(x => x["c"].AsInt32).Should().Equal(all.Select(_ => 1));
            groups.Select(x => x["t"]).Should().Equal(_instants.Select(x => new BsonValue(x)));
            db.Execute("SELECT { x: MAX(*.t), y: MIN(*.t), d: COUNT(DISTINCT(*.t)) } FROM rows").Single().AsDocument.Values
                .Should().Equal(new BsonValue(_instants.Last()), new BsonValue(_instants[0]), new BsonValue(_instants.Length));
        }

        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Include_follows_a_reference_to_a_date(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:");
            FillDates(db, false);
            db.GetCollection("refs").Insert(_instants.Select((x, i) => new BsonDocument { ["_id"] = i, ["r"] = new BsonDocument { ["$id"] = x, ["$ref"] = "dates" } }));

            foreach (var row in db.GetCollection("refs").Include("$.r").FindAll()) row["r"]["n"].AsInt32.Should().Be(row["_id"].AsInt32);
            // the reference survives being written back
            db.Execute("UPDATE refs SET x = 1").Single().AsInt32.Should().Be(_instants.Length);
            foreach (var row in db.GetCollection("refs").Include("$.r").FindAll()) row["r"]["n"].AsInt32.Should().Be(row["_id"].AsInt32);
        }

        /// <summary>What an expression computes from a date is still the local time, with and without the instant behind it.</summary>
        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Computed_values_still_use_local_time(string zone)
        {
            using var local = new LocalZone(zone);
            foreach (var instant in _instants)
            {
                var document = BsonSerializer.Deserialize(BsonSerializer.Serialize(DateRow(instant, 1)));
                var date = instant.ToLocalTime();
                BsonValue Run(string source) => BsonExpression.Create(source).ExecuteScalar(document, Collation.Binary);

                document["t"].AsDateTime.Should().Be(date);
                ((DateTime)document["t"]).Should().Be(date);
                document["t"].RawValue.Should().Be(date);
                Run("HOUR($.t)").AsInt32.Should().Be(date.Hour);
                Run("DAY($.t)").AsInt32.Should().Be(date.Day);
                Run("STRING($.t)").AsString.Should().Contain(instant.ToString("o"), "a date as text is in UTC");
                Run("HOUR(TO_UTC($.t))").AsInt32.Should().Be(instant.Hour);
                Run("HOUR(TO_LOCAL(TO_UTC($.t)))").AsInt32.Should().Be(date.Hour);
                Run("DATEADD('d', 0, $.t)").AsDateTime.Should().Be(date);
            }
        }

        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Dates_with_equal_instants_are_equal_and_have_equal_hashes(string zone)
        {
            using var local = new LocalZone(zone);
            var read = _instants.Select(x => BsonSerializer.Deserialize(BsonSerializer.Serialize(new BsonDocument { ["t"] = x }))["t"]).ToArray();

            for (var i = 0; i < read.Length; i++)
            {
                var utc = new BsonValue(_instants[i]);
                read[i].Should().Be(utc);
                read[i].GetHashCode().Should().Be(utc.GetHashCode());
                for (var j = 0; j < read.Length; j++) Math.Sign(read[i].CompareTo(read[j])).Should().Be(i.CompareTo(j));
                JsonSerializer.Deserialize(JsonSerializer.Serialize(read[i])).Should().Be(utc);
            }

            foreach (var sentinel in new[] { DateTime.MinValue, DateTime.MaxValue })
            {
                var stored = BsonSerializer.Deserialize(BsonSerializer.Serialize(new BsonDocument { ["t"] = sentinel }))["t"];
                stored.AsDateTime.Should().Be(sentinel);
                stored.Should().Be(new BsonValue(sentinel));
                JsonSerializer.Deserialize(JsonSerializer.Serialize(new BsonValue(sentinel))).AsDateTime.Should().Be(sentinel);
            }
        }
    }
}
