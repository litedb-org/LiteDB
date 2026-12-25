using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>Index keys, sort keys and values outside of rebuilds and upgrades.</summary>
    public partial class RepeatedLocalHour_Tests
    {
        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void New_index_finds_every_instant(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(_instants.Select(Row));

            rows.EnsureIndex("t", "$.t", true);
            rows.EnsureIndex("multi", "$.list[*].t");

            foreach (var instant in _instants)
            {
                rows.Find(BsonExpression.Create("$.t = @0", new BsonValue(instant))).Should().ContainSingle();
                rows.Find(BsonExpression.Create("$.list[*].t ANY = @0", new BsonValue(instant))).Should().ContainSingle();
            }
        }

        /// <summary>Only the hour that summer time repeats: .NET marks its first pass, so the default local dates keep it too.</summary>
        [Theory]
        [InlineData("Europe/Vienna")]
        [InlineData("America/New_York")]
        [InlineData("Australia/Lord_Howe")]
        public void Reading_and_writing_a_document_back_keeps_a_repeated_hour(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:");
            var instants = _instants.Where(x => x.Year == 2020).ToArray();
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("t", "$.t", true);
            rows.Insert(instants.Select(Row));

            foreach (var row in rows.FindAll().ToList())
            {
                row["t"].AsDateTime.Kind.Should().Be(DateTimeKind.Local);
                rows.Update(row).Should().BeTrue();
            }

            db.UtcDate = true;
            rows.FindAll().Select(x => x["t"].AsDateTime).Should().Equal(instants);
            foreach (var instant in instants) rows.Find(Query.EQ("$.t", instant)).Should().ContainSingle();
        }

        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Order_by_sorts_by_instant(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:") { UtcDate = true };
            var rows = db.GetCollection("rows");
            var pad = new string('x', 900);
            const int copies = 25;
            rows.Insert(Enumerable.Range(0, copies).SelectMany(n => Enumerable.Reverse(_instants).Select(x => new BsonDocument { ["t"] = x, ["n"] = n, ["pad"] = pad })));
            var expected = _instants.SelectMany(x => Enumerable.Repeat(x, copies)).ToArray();

            rows.Query().OrderBy("$.t").ToEnumerable().Select(x => x["t"].AsDateTime).Should().Equal(expected);
            HasSpilled(db).Should().BeFalse("dates alone fit into memory");
            rows.Query().OrderBy("{t:$.t, pad:$.pad}").ToEnumerable().Select(x => x["t"].AsDateTime).Should().Equal(expected);
            HasSpilled(db).Should().BeTrue("several containers were written and merged");
            rows.Query().OrderBy("$.t").ThenBy("$.pad").ToEnumerable().Select(x => x["t"].AsDateTime).Should().Equal(expected);
        }

        /// <summary>
        /// Merging spilled containers compares keys that were written and read again. Local time went wrong there for
        /// scalar dates with UtcDate, and for dates in documents without it. Without UtcDate the documents themselves carry
        /// local dates, which cannot name the hour that Moscow repeated in 2014.
        /// </summary>
        [Theory]
        [InlineData("Europe/Moscow", "2014-10-25T20:00:00Z", "$.t", true, 70000)]
        [InlineData("Europe/Vienna", "2020-10-24T23:00:00Z", "$.t", false, 70000)]
        [InlineData("Europe/Moscow", "2014-10-25T20:00:00Z", "{t:$.t, pad:$.pad}", true, 4000)]
        [InlineData("Europe/Vienna", "2020-10-24T23:00:00Z", "{t:$.t, pad:$.pad}", false, 4000)]
        public void Order_by_merges_spilled_keys_by_instant(string zone, string start, string key, bool utcDate, int count)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:") { UtcDate = utcDate };
            var rows = db.GetCollection("rows");
            var first = DateTime.Parse(start, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
            var pad = count < 10000 ? new string('x', 900) : "";
            rows.Insert(Enumerable.Range(0, count).Select(i => new BsonDocument { ["_id"] = i, ["t"] = first.AddMinutes(30 * (7 - i % 8)), ["pad"] = pad }));

            var sorted = rows.Query().OrderBy(key).ToEnumerable().Select(x => 7 - x["_id"].AsInt32 % 8).ToArray();

            HasSpilled(db).Should().BeTrue();
            sorted.Should().HaveCount(count).And.BeInAscendingOrder();
        }

        private static bool HasSpilled(LiteDatabase db)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic;
            var engine = typeof(LiteDatabase).GetField("_engine", any).GetValue(db);
            return ((SortDisk)typeof(LiteEngine).GetField("_sortDisk", any).GetValue(engine)).HasSpilled;
        }

        /// <summary>Computed keys depend on local time, before and after. Reading UTC dates for them would change their meaning.</summary>
        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Computed_index_keeps_local_time(string zone)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            int[][] expected;
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, CompactStorage = CompactStorageMode.Legacy }))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(_instants.Where(x => x.Year == 2020).Select(Row));
                expected = Enumerable.Range(0, 24).Select(h => rows.Find("HOUR($.t) = " + h).Select(x => x["_id"].AsInt32).ToArray()).ToArray();
                expected.Sum(x => x.Length).Should().Be(rows.Count());

                rows.EnsureIndex("hour", "HOUR($.t)");
                AssertHours(rows, expected);
                db.Rebuild();
                AssertHours(rows, expected);
            }

            MakeFileOfVersion5(file.Filename, null);
            using var migrated = new LiteDatabase(file.Filename);
            AssertHours(migrated.GetCollection("rows"), expected);
        }

        private static void AssertHours(ILiteCollection<BsonDocument> rows, int[][] expected)
        {
            for (var h = 0; h < 24; h++)
            {
                rows.Query().Where("HOUR($.t) = " + h).GetPlan()["index"]["name"].AsString.Should().Be("hour");
                rows.Find("HOUR($.t) = " + h).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(expected[h]);
            }
        }

        /// <summary>
        /// An expression reads UTC dates only if that cannot change its keys. Every expression of the second list does
        /// change them, which shows that the comparison can fail.
        /// </summary>
        [Fact]
        public void Only_expressions_with_the_same_keys_for_utc_and_local_dates_read_utc()
        {
            using var local = new LocalZone("Europe/Vienna");
            // an ordinary hour, and both passes of the repeated one
            var ordinary = new DateTime(2020, 7, 1, 22, 30, 0, DateTimeKind.Utc);
            var repeated = new DateTime(2020, 10, 25, 0, 30, 0, DateTimeKind.Utc);
            string Keys(string source, DateTime instant, bool utcDate)
            {
                var document = BsonSerializer.Deserialize(BsonSerializer.Serialize(Row(instant, 7)), utcDate);
                var keys = BsonExpression.Create(source).GetIndexKeys(document, Collation.Binary);
                return JsonSerializer.Serialize(new BsonArray(keys));
            }

            foreach (var source in _indexes.Select(x => x.Expression).Concat(new[]
            {
                "$", "$.list[0].t", "$.list[-1]", "MAP($.list[*] => @.t)", "MAP($.list[*] => {x:@.t})", "FILTER($.list[*] => @.t = $.t)",
                "IIF($.t > $.array[0], $.t, $.nested.t)", "IIF($.t = $.nested.t AND $._id > 1, $.t, 1)", "MAX($.list[*].t)", "FIRST($.array[*])",
                "[$.t, $._id]", "ITEMS($.array)", "DISTINCT($.array[*])", "$.t = $.nested.t", "$.t BETWEEN $.t AND $.nested.t", "COUNT($.array[*])",
                "{n:LENGTH($.array), t:$.t}", "IIF(IS_NULL($.t), 1, $.t)", "DATETIME($.t)", "DATETIME('2020-01-01T10:00:00')", "TO_UTC($.t)",
                "BOOLEAN($.t)", "LOWER($.t)", "$.t * 2", "[ABS($._id), $.t]", "$.list[IS_DATETIME(@.t)].t", "LENGTH($.t)",
                "['a' LIKE 'A%', $.t]", "IIF($.t LIKE '2%', 1, $.t)", "$.t = $.nested.t OR $._id > 100"
            }))
            {
                IndexDateKind.IsIrrelevant(BsonExpression.Create(source)).Should().BeTrue(source);
                foreach (var instant in new[] { ordinary, repeated, repeated.AddHours(1) })
                    Keys(source, instant, true).Should().Be(Keys(source, instant, false), "{0} at {1:u}", source, instant);
            }

            foreach (var source in new[]
            {
                "HOUR($.t)", "DAY($.t)", "MAP($.list[*] => HOUR(@.t))", "$.list[HOUR(@.t) = 0].t", "{h:HOUR($.t)}", "COALESCE(HOUR($.t), 1)",
                "IIF(HOUR($.t) = 0, $.t, 1)", "HOUR(MAX($.array[*]))",
                "IIF($._id = 1, 1, HOUR($.t))", "IIF($._id = 7, HOUR($.t), 1)", "$._id > 0 AND HOUR($.t) = 0", "HOUR($.t) = 0 OR $._id = 1"
            })
            {
                IndexDateKind.IsIrrelevant(BsonExpression.Create(source)).Should().BeFalse(source);
                Keys(source, ordinary, true).Should().NotBe(Keys(source, ordinary, false), source);
            }

            foreach (var source in new[] { "STRING($.t)", "DATEADD('h', 1, $.t)", "TO_LOCAL($.t)", "'' + $.t", "JSON(STRING($.t))" })
            {
                IndexDateKind.IsIrrelevant(BsonExpression.Create(source)).Should().BeFalse(source);
            }
        }

        /// <summary>Keys of v4 can be whole documents and arrays. The date is one that local time cannot name in Moscow.</summary>
        [Fact]
        public void Legacy_document_and_array_keys_keep_every_instant()
        {
            using var local = new LocalZone("Europe/Moscow");

            foreach (var instant in new[] { "2014-10-25T21:30:00Z", "2014-10-25T22:30:00Z" }.Select(x => DateTime.Parse(x, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)))
            {
                var document = BsonSerializer.Serialize(new BsonDocument { ["0"] = instant });
                var fromDocument = new ByteReader(new[] { (byte)BsonType.Document }.Concat(document).ToArray()).ReadBsonValue(0);
                var fromArray = new ByteReader(new[] { (byte)BsonType.Array }.Concat(document).ToArray()).ReadBsonValue(0);

                fromDocument["0"].AsDateTime.ToUniversalTime().Should().Be(instant);
                fromArray[0].AsDateTime.ToUniversalTime().Should().Be(instant);
            }
        }

        [Fact]
        public void New_unique_index_names_the_exact_duplicate_near_the_start_of_the_range()
        {
            using var local = new LocalZone("America/New_York");
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            var instant = new DateTime(1, 1, 1, 0, 30, 0, DateTimeKind.Utc);
            rows.Insert(new[] { new BsonDocument { ["t"] = instant }, new BsonDocument { ["t"] = instant } });

            Action create = () => rows.EnsureIndex("t", "$.t", true);

            create.Should().Throw<LiteException>().WithMessage("*0001-01-01T00:30:00*");
        }

        /// <summary>#2357: two local times can become one instant. The error of a new unique index has to say so.</summary>
        [Fact]
        public void New_unique_index_explains_a_collision_around_a_daylight_saving_change()
        {
            using var local = new LocalZone("Europe/Vienna");
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["t"] = new DateTime(2020, 3, 29, 2, 30, 0) });
            rows.Insert(new BsonDocument { ["t"] = new DateTime(2020, 3, 29, 3, 30, 0) });

            Action create = () => rows.EnsureIndex("t", "$.t", true);

            create.Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY).WithMessage("*daylight saving*");
            rows.Count().Should().Be(2);
            db.Execute("SELECT $ FROM $indexes WHERE collection = 'rows'").ToEnumerable().Should().ContainSingle("only _id is left");
        }

        /// <summary>The documents keep these two in every zone.</summary>
        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Rebuild_keeps_minimum_and_maximum(string zone)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("t", "$.t", true);
            rows.Insert(new[] { DateTime.MinValue, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.MaxValue }.Select(Row));

            for (var rebuild = 0; rebuild < 2; rebuild++)
            {
                rows.FindById(0)["t"].AsDateTime.Should().Be(DateTime.MinValue);
                rows.FindById(2)["t"].AsDateTime.Should().Be(DateTime.MaxValue);
                rows.Query().OrderBy("$.t").ToEnumerable().Select(x => x["_id"].AsInt32).Should().Equal(0, 1, 2);
                db.Rebuild();
            }
        }

        [Fact]
        public void Truncate_keeps_kind_milliseconds_and_the_mark_of_a_repeated_hour()
        {
            using var local = new LocalZone("Europe/Vienna");
            foreach (var hour in new[] { 0, 1 })
            {
                var utc = new DateTime(2020, 10, 25, hour, 30, 0, 123, DateTimeKind.Utc);
                var truncated = utc.AddTicks(4567).ToLocalTime().Truncate();
                truncated.Kind.Should().Be(DateTimeKind.Local);
                truncated.ToUniversalTime().Should().Be(utc);
            }
            foreach (var kind in new[] { DateTimeKind.Utc, DateTimeKind.Local, DateTimeKind.Unspecified })
            {
                var truncated = new DateTime(2020, 1, 2, 3, 4, 5, 678, kind).AddTicks(9999).Truncate();
                truncated.Should().Be(new DateTime(2020, 1, 2, 3, 4, 5, 678, kind));
                truncated.Kind.Should().Be(kind);
            }
            DateTime.MaxValue.Truncate().Should().Be(DateTime.MaxValue);
            DateTime.MinValue.Truncate().Should().Be(DateTime.MinValue);
        }
    }
}
