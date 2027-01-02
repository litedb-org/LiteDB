using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>The ways in which a date can leave a document and come back.</summary>
    public partial class RepeatedLocalHour_Tests
    {
        private class Appointment
        {
            public DateTimeOffset Id { get; set; }
            public DateTimeOffset? At { get; set; }
            public string Name { get; set; }
        }

        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void A_class_with_offset_dates_can_be_written_back(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Appointment>("rows");
            var dates = _instants.SelectPlain(x => new DateTimeOffset(x)).ToArray();
            rows.Insert(dates.Select((x, i) => new Appointment { Id = x, At = x, Name = "n" + i }));

            foreach (var row in rows.FindAll().ToList())
            {
                row.Name += "!";
                rows.Update(row).Should().BeTrue();
            }

            var all = rows.FindAll().ToList();
            all.Select(x => x.Name).Should().Equal(dates.Select((_, i) => "n" + i + "!"));
            all.SelectPlain(x => x.Id).Should().Equal(dates);
            all.SelectPlain(x => x.At.Value).Should().Equal(dates);

            rows.DeleteAll();
            foreach (var end in new[] { DateTimeOffset.MinValue, DateTimeOffset.MaxValue })
            {
                rows.Insert(new Appointment { Id = end, At = end, Name = "end" });
                var row = rows.FindById(new BsonValue(end.UtcDateTime));
                row.At.Should().Be(end);
                rows.Update(row).Should().BeTrue();
                rows.Delete(new BsonValue(end.UtcDateTime)).Should().BeTrue();
            }
        }

        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Copies_and_parameters_keep_the_instant(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:");
            FillDates(db, false);
            var rows = db.GetCollection("dates");

            foreach (var row in rows.FindAll().ToList())
            {
                var n = row["n"].AsInt32;
                int[] Find(BsonExpression predicate) => rows.Find(predicate).Select(x => x["n"].AsInt32).ToArray();

                Find(BsonExpression.Create("$.t = @0", row["t"])).Should().Equal(n);
                Find(Query.EQ("$.t", row["t"])).Should().Equal(n);
                Find(Query.Between("$.t", row["t"], row["t"])).Should().Equal(n);
                Find(Query.In("$.t", row["t"])).Should().Equal(n);
                rows.FindById(new BsonValue((object)row["_id"]))["n"].AsInt32.Should().Be(n);
                new BsonValue(new Dictionary<string, object> { ["x"] = row["t"] })["x"].Should().Be(row["t"]);
                new BsonValue((object)new List<object> { row["t"] })[0].Should().Be(row["t"]);
            }
        }

        [Theory]
        [MemberData(nameof(ZoneModeAndKind))]
        public void A_projection_returns_the_kind_of_the_setting(string zone, string password, ConnectionType connection, bool utcDate)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password, Connection = connection });
            FillDates(db, utcDate);

            foreach (var select in new[] { "SELECT { t: $.t } FROM dates", "SELECT { t: $._id } FROM dates", "SELECT $ FROM dates", "SELECT { t: $.t } FROM dates ORDER BY t" })
            {
                var dates = db.Execute(select).ToList().Select(x => x["t"].AsDateTime).ToList();
                dates.Should().Equal(utcDate ? _instants : _instants.Select(x => x.ToLocalTime()), select);
                dates.SelectPlain(x => x.Kind).Distinct().Should().Equal(utcDate ? DateTimeKind.Utc : DateTimeKind.Local);
            }
        }

        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Text_with_an_offset_names_the_instant(string zone)
        {
            using var local = new LocalZone(zone);
            var root = new BsonDocument();
            BsonValue Run(string source, params BsonValue[] args) => BsonExpression.Create(source, args).ExecuteScalar(root, Collation.Binary);

            foreach (var instant in _instants)
            {
                var expected = new BsonValue(instant);
                var text = instant.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
                foreach (var value in new[]
                {
                    Run("DATETIME(@0)", text + "Z"), Run("DATETIME(@0, 'en-US')", text + "Z"), Run("DATE(@0)", text + "Z"),
                    Run("DATETIME_UTC(@0)", text), Run("DATETIME_UTC(@0, 'en-US')", text), Run("DATETIME_UTC(@0)", text + "Z"),
                    Run("DATETIME(DATETIME_UTC(@0), 'en-US')", text), Run("DATETIME_UTC(DATETIME_UTC(@0))", text), Run("DATETIME_UTC(DATETIME_UTC(@0), 'en-US')", text),
                    Run("{\"$date\":\"" + text + "Z\"}"), JsonSerializer.Deserialize("{\"$date\":\"" + text + "Z\"}"), JsonSerializer.Deserialize("{\"$date\":\"" + text + "\"}")
                })
                {
                    value.Should().Be(expected);
                    value.AsDateTime.Should().Be(instant.ToLocalTime()).And.BeIn(DateTimeKind.Local);
                }

                if (instant.Year == 2014) Run("DATETIME(@0)", instant.AddHours(9).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) + "+09:00").Should().Be(expected);
            }

            // without an offset it is a local time, as before
            var plain = new DateTime(2020, 7, 1, 12, 30, 0);
            Run("DATETIME('2020-07-01T12:30:00')").AsDateTime.Should().Be(plain);
            Run("DATETIME('2020-07-01T12:30:00')").Should().Be(new BsonValue(plain));
            Run("DATETIME('01.07.2020', 'de-DE')").AsDateTime.Should().Be(plain.Date);
            Run("DATETIME('no date')").IsNull.Should().BeTrue();
            JsonSerializer.Deserialize("{\"$date\":\"2020-07-01T12:30:00.1234567Z\"}").AsDateTime.ToUniversalTime()
                .Should().Be(new DateTime(2020, 7, 1, 12, 30, 0, 123, DateTimeKind.Utc));
            Assert.Throws<FormatException>(() => JsonSerializer.Deserialize("{\"$date\":\"no date\"}"));

            // written in UTC or in this zone
            foreach (var end in new[] { DateTime.MinValue, DateTime.MaxValue })
            {
                foreach (var text in new[] { end.ToString("o"), end.ToString("o") + "Z", end.ToString("o") + "+00:00", end.ToUniversalTime().ToString("o") })
                {
                    var value = JsonSerializer.Deserialize("{\"$date\":\"" + text + "\"}");
                    value.AsDateTime.Should().Be(end);
                    // local time also ends there, so look at what goes into a document
                    BsonSerializer.Serialize(new BsonDocument { ["x"] = value }).Should().Equal(BsonSerializer.Serialize(new BsonDocument { ["x"] = end }), text);
                }
            }

            // less than what a document can store
            JsonSerializer.Deserialize("{\"$date\":\"0001-01-01T00:00:00.0004Z\"}").Should().Be(new BsonValue(DateTime.MinValue));
            // a time without a date is today, however UTC is written
            Run("DATETIME('10:30+00:00')").Should().Be(Run("DATETIME('10:30Z')"));

            // the offset leads out of the range
            foreach (var end in new[] { DateTime.MinValue, DateTime.MinValue.AddMinutes(30), DateTime.MaxValue.Date.AddHours(23.5) })
            {
                var text = DateTime.SpecifyKind(end, DateTimeKind.Local).ToString("o");
                JsonSerializer.Deserialize("{\"$date\":\"" + text + "\"}").AsDateTime.Should().Be(end, text);
                Run("DATETIME(@0)", text).AsDateTime.Should().Be(end, text);
            }
        }

        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Csv_names_the_instant(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:");
            FillDates(db, false);
            using var file = new TempFile();
            var path = file.Filename + ".csv";

            try
            {
                db.Execute("SELECT { n, t } INTO $file({ filename: '" + path.Replace('\\', '/') + "', header: false }) FROM dates").Single().AsInt32.Should().Be(_instants.Length);
                File.ReadAllLines(path).Should().Equal(_instants.Select((x, i) => i + ",\"" + x.ToString("o") + "\""));
            }
            finally
            {
                File.Delete(path);
            }
        }

        /// <summary>
        /// Some zones moved the clock so that .NET calls the local time of a real instant invalid. A date that was read is no
        /// mistake of the caller.
        /// </summary>
        [Fact]
        public void A_date_that_was_read_is_never_refused_as_an_invalid_local_time()
        {
            using var local = new LocalZone("Europe/Vienna");
            var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), RejectInvalidLocalTime = true, LocalTimeZone = SkippedHour() });
            using var db = new LiteDatabase(engine);
            var rows = db.GetCollection("rows");
            var instant = new DateTime(2020, 7, 1, 10, 30, 0, DateTimeKind.Utc);
            rows.Insert(new BsonDocument { ["_id"] = 1, ["t"] = instant });

            rows.Update(rows.FindById(1)).Should().BeTrue();
            rows.Invoking(x => x.Update(new BsonDocument { ["_id"] = 1, ["t"] = instant.ToLocalTime() })).Should().Throw<ArgumentException>();
        }

        /// <summary>A zone that skips the local hour from 12:00 on 2020-07-01.</summary>
        private static TimeZoneInfo SkippedHour() => TimeZoneInfo.CreateCustomTimeZone("skip", TimeSpan.FromHours(1), "skip", "skip", "skip", new[]
        {
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2020, 1, 1), new DateTime(2020, 12, 31), TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 12, 0, 0), 7, 1),
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 12, 0, 0), 10, 1))
        });

        /// <summary>These two map to UTC dates, and every document stores them without a kind.</summary>
        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Offset_dates_at_the_ends_of_the_range_are_equal_to_the_stored_ones(string zone)
        {
            using var local = new LocalZone(zone);

            foreach (var indexed in new[] { false, true })
            foreach (var utcDate in new[] { false, true })
            foreach (var end in new[] { DateTimeOffset.MinValue, DateTimeOffset.MaxValue })
            {
                using var db = new LiteDatabase(":memory:") { UtcDate = utcDate };
                var rows = db.GetCollection<Appointment>("rows");
                if (indexed) rows.EnsureIndex(x => x.At);
                var other = new DateTimeOffset(2020, 7, 1, 0, 0, 0, TimeSpan.Zero);
                rows.Insert(new[] { end, other }.Select(x => new Appointment { Id = x, At = x, Name = "row" }));

                rows.Find(x => x.At == end).Should().ContainSingle().Which.At.Should().Be(end);
                rows.Find(x => x.At <= DateTimeOffset.MaxValue && x.At >= DateTimeOffset.MinValue).Should().HaveCount(2);
                rows.Query().Where(x => x.At < DateTimeOffset.MaxValue).Count().Should().Be(end == DateTimeOffset.MaxValue ? 1 : 2);
                rows.Query().Where(x => x.At > DateTimeOffset.MinValue).Count().Should().Be(end == DateTimeOffset.MinValue ? 1 : 2);
                if (end == DateTimeOffset.MaxValue) db.GetCollection("rows").Count("TO_UTC($.At) < @0", end.UtcDateTime).Should().Be(1);
                else db.GetCollection("rows").Count("TO_LOCAL($.At) > @0", end.UtcDateTime).Should().Be(1);
                rows.DeleteMany(x => x.At != end).Should().Be(1);
                rows.FindAll().Should().ContainSingle().Which.At.Should().Be(end);
            }
        }

        [Fact]
        public void A_duplicate_date_that_was_read_is_not_explained_by_summer_time()
        {
            using var local = new LocalZone("Europe/Vienna");
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            var instant = new DateTime(2020, 10, 25, 0, 30, 0, DateTimeKind.Utc);
            rows.Insert(new BsonDocument { ["_id"] = instant });
            string Message(BsonDocument document) => Assert.Throws<LiteException>(() => rows.Insert(document)).Message;

            Message(rows.FindAll().ToList().Single()).Should().NotContain("daylight");
            Message(new BsonDocument { ["_id"] = instant.ToLocalTime() }).Should().Contain("daylight");
        }

        /// <summary>A sort that does not fit into memory keeps its keys in a file, where MaxValue must stay itself.</summary>
        [Fact]
        public void A_sort_on_disk_keeps_the_last_dates_apart()
        {
            using var local = new LocalZone("Europe/Vienna");
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            // compared as an instant, MaxValue is less than a millisecond after the other
            var last = new DateTime(9999, 12, 31, 22, 59, 59, 999, DateTimeKind.Utc);
            const int count = 70000;
            rows.Insert(Enumerable.Range(0, count).Select(i => new BsonDocument { ["_id"] = i, ["t"] = i % 2 == 0 ? DateTime.MaxValue : last }));

            var order = rows.Query().OrderBy("$.t").Select("{ i: $._id }").ToEnumerable().Select(x => x["i"].AsInt32 % 2).ToArray();
            order.Should().HaveCount(count);
            order.Take(count / 2).Sum().Should().Be(count / 2);
        }

        /// <summary>A document does not store the kind of these values. An index must not order them by it.</summary>
        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Min_and_max_dates_have_no_kind(string zone)
        {
            using var local = new LocalZone(zone);

            foreach (var end in new[] { DateTime.MinValue, DateTime.MaxValue })
            {
                var utc = new BsonValue(DateTime.SpecifyKind(end, DateTimeKind.Utc));
                utc.Should().Be(new BsonValue(end));
                utc.GetHashCode().Should().Be(new BsonValue(end).GetHashCode());
                foreach (var kind in new[] { DateTimeKind.Utc, DateTimeKind.Local, DateTimeKind.Unspecified })
                foreach (var function in new[] { "TO_UTC(@0)", "TO_LOCAL(@0)", "TO_LOCAL(TO_UTC(@0))" })
                {
                    var result = BsonExpression.Create(function, new BsonValue(DateTime.SpecifyKind(end, kind))).ExecuteScalar(new BsonDocument(), Collation.Binary);
                    result.AsDateTime.Should().Be(end).And.BeIn(function == "TO_UTC(@0)" ? DateTimeKind.Utc : DateTimeKind.Local);
                    result.Should().Be(new BsonValue(end));
                }
                JsonSerializer.Serialize(utc).Should().Contain(end.ToString("o") + "Z");

                using var db = new LiteDatabase(":memory:");
                var rows = db.GetCollection("rows");
                foreach (var expression in new[] { "$.t", "{ t: $.t }", "STRING($.t)", "TO_UTC($.t)", "TO_LOCAL($.t)", "HOUR(TO_UTC($.t))" })
                {
                    rows.DeleteAll();
                    rows.EnsureIndex("x", expression, expression != "HOUR(TO_UTC($.t))");
                    rows.Insert(new BsonDocument { ["_id"] = 1, ["t"] = utc });
                    // close to the end of the range, where a wrong offset would change the order
                    if (expression == "$.t") rows.Insert(_instants.Where(x => x.Year == end.Year).Select((x, i) => new BsonDocument { ["_id"] = i + 2, ["t"] = x }));
                    var stored = rows.FindById(1)["t"];
                    rows.Find(BsonExpression.Create(expression + " = " + expression.Replace("$.t", "@0"), stored)).Select(x => x["_id"].AsInt32).Should().Equal(1);
                    if (expression == "$.t") rows.Invoking(x => x.Insert(new BsonDocument { ["_id"] = 100, ["t"] = end })).Should().Throw<LiteException>();
                    rows.DropIndex("x");
                }
            }
        }
    }
}
