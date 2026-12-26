using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>Index keys that depend on the local zone: DateTime.MinValue and MaxValue, and parts of dates.</summary>
    public partial class RepeatedLocalHour_Tests
    {
        /// <summary>A key kept the ticks of MaxValue in the file, but lost those below a millisecond when it was read east of UTC.</summary>
        [Theory]
        [MemberData(nameof(ZoneAndMode))]
        public void Min_and_max_dates_are_found_by_an_index(string zone, string password, ConnectionType connection)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Password = password, Connection = connection, CompactStorage = CompactStorageMode.Legacy };

            void Check(LiteDatabase db)
            {
                var rows = db.GetCollection("rows");
                int[] Find(string predicate, DateTime value)
                {
                    var query = rows.Query().Where(BsonExpression.Create(predicate, new BsonValue(value)));
                    query.GetPlan()["index"]["name"].AsString.Should().Be("t");
                    return query.ToEnumerable().Select(x => x["_id"].AsInt32).ToArray();
                }

                Find("$.t = @0", DateTime.MaxValue).Should().Equal(3);
                Find("$.t = @0", DateTime.MinValue).Should().Equal(1);
                Find("$.t < @0", DateTime.MaxValue).Should().Equal(1, 2);
                Find("$.t > @0", DateTime.MinValue).Should().Equal(2, 3);
                Find("$.t >= @0", DateTime.MaxValue).Should().Equal(3);
                rows.Invoking(x => x.Insert(new BsonDocument { ["_id"] = 4, ["t"] = DateTime.MaxValue })).Should().Throw<LiteException>()
                    .Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
                rows.Count().Should().Be(3);
            }

            using (var db = new LiteDatabase(settings))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("t", "$.t", true);
                rows.Insert(new[] { DateTime.MinValue, new DateTime(2020, 1, 1), DateTime.MaxValue }.Select((x, i) => new BsonDocument { ["_id"] = i + 1, ["t"] = x }));
                Check(db);
                // the key does not move when the document is written again
                rows.Update(rows.FindAll().ToList()).Should().Be(3);
                rows.UpdateMany("{ n: 1 }", BsonExpression.Create("$.t = @0", new BsonValue(DateTime.MaxValue))).Should().Be(1);
                Check(db);
            }

            using (var db = new LiteDatabase(settings))
            {
                Check(db);
                db.Rebuild();
                Check(db);
            }

            MakeFileOfVersion5(file.Filename, password);
            using var migrated = new LiteDatabase(settings);
            Check(migrated);
            migrated.GetCollection("rows").DeleteMany(BsonExpression.Create("$.t = @0", new BsonValue(DateTime.MaxValue))).Should().Be(1);
        }

        private static readonly string[] _dateParts =
        {
            "HOUR($.t)", "DAY($.nested.t)", "MONTH($.t)", "DATEADD('h', 30, $.t)", "DATEDIFF('d', $.t, $.other)", "HOUR($.list[0])", "MAP($.list[*] => HOUR(@))", "FORMAT($.t, 'HH:mm')",
            "YEAR($.t)", "MINUTE($.t)", "SECOND($.t)"
        };

        /// <summary>
        /// A caller can write UTC dates, local ones, or ones without a kind. The keys must not depend on it, because the
        /// document does not store it, and without an index the query cannot see it.
        /// </summary>
        [Theory]
        [MemberData(nameof(ZoneNames))]
        [InlineData("Europe/London")] // no offset in winter, but not UTC
        public void Date_parts_give_the_same_rows_with_and_without_an_index(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:");
            // one is skipped by summer time in Vienna
            var dates = _instants.SelectMany(x => new[] { x, x.ToLocalTime() })
                .Concat(new[] { new DateTime(2020, 3, 29, 2, 30, 0), new DateTime(2020, 7, 1, 12, 0, 0), DateTime.MinValue, DateTime.MaxValue }).ToArray();
            BsonDocument Row(int i, DateTime date) => new BsonDocument
            {
                ["_id"] = i, ["t"] = date, ["nested"] = new BsonDocument { ["t"] = date }, ["list"] = new BsonArray { date, 1 }, ["other"] = new DateTime(2020, 7, 1, 12, 0, 0, DateTimeKind.Utc)
            };
            // DATEADD would leave the range
            var inside = dates.Where(x => x.Year > 1 && x.Year < 9999).ToArray();

            foreach (var part in _dateParts)
            {
                var rows = part.StartsWith("DATEADD") ? inside : dates;
                var any = part.StartsWith("MAP") ? " ANY" : "";
                var plain = db.GetCollection("plain");
                var indexed = db.GetCollection("indexed");
                plain.DeleteAll();
                db.DropCollection("indexed");
                indexed.EnsureIndex("part", part);
                plain.Insert(rows.Select((x, i) => Row(i, x)));
                indexed.Insert(rows.Take(20).Select((x, i) => Row(i, x)));
                // the rest arrives by update
                indexed.Insert(rows.Skip(20).Select((x, i) => Row(i + 20, DateTime.UtcNow)));
                foreach (var i in Enumerable.Range(20, rows.Length - 20)) indexed.Update(Row(i, rows[i])).Should().BeTrue();

                // the keys need other dates, but the caller's document must stay as it is
                var mine = Row(rows.Length, rows[0]);
                indexed.Insert(mine);
                indexed.Update(mine).Should().BeTrue();
                foreach (var date in new[] { mine["t"], mine["nested"]["t"], mine["list"][0] }) date.AsDateTime.Should().Be(rows[0]).And.BeIn(rows[0].Kind);
                indexed.Delete(rows.Length).Should().BeTrue();

                foreach (var utcDate in new[] { false, true, false })
                {
                    db.UtcDate = utcDate;
                    foreach (var key in plain.Query().Select("{ k: " + (any == "" ? part : "HOUR($.list[0])") + " }").ToEnumerable().Select(x => x["k"]).Distinct().ToList())
                    {
                        var predicate = BsonExpression.Create(part + any + " = @0", key);
                        var query = indexed.Query().Where(predicate);
                        query.GetPlan()["index"]["name"].AsString.Should().Be(utcDate && zone != "UTC" ? "_id" : "part");
                        query.ToEnumerable().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(plain.Find(predicate).Select(x => x["_id"].AsInt32), "{0} = {1}, utc {2}", part, key, utcDate);
                    }
                    if (any == "") indexed.Query().OrderBy(part).ToEnumerable().Select(x => x["_id"].AsInt32).Should().HaveCount(rows.Length);
                }
            }
        }

        [Fact]
        public void Delete_many_by_the_hour_removes_the_same_rows_with_and_without_an_index()
        {
            using var local = new LocalZone("Europe/Vienna");
            using var db = new LiteDatabase(":memory:");
            var ten = new DateTime(2020, 7, 1, 10, 0, 0, DateTimeKind.Utc);

            foreach (var name in new[] { "plain", "indexed" })
            {
                var rows = db.GetCollection(name);
                if (name == "indexed") rows.EnsureIndex("hour", "HOUR($.t)");
                rows.Insert(new[] { ten, ten.AddHours(-2) }.Select((x, i) => new BsonDocument { ["_id"] = i, ["t"] = x }));
                rows.DeleteMany("HOUR($.t) = 10").Should().Be(1);
                rows.FindAll().Single()["_id"].AsInt32.Should().Be(0, "10:00Z is 12:00 in Vienna");
            }
        }

        /// <summary>These keys hold or compute from a date that was just written. They must equal the keys of the stored document.</summary>
        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Keys_of_written_documents_equal_those_of_a_new_index(string zone)
        {
            using var local = new LocalZone(zone);
            var expressions = new[] { "COALESCE($.t, HOUR($.s))", "IIF(HOUR($.t) > 30, 1, $.t)", "STRING($.t)", "'x' + $.t", "{ h: HOUR($.t), t: $.t }", "[$.t, DAY($.t)]", "TO_UTC($.t)", "TO_LOCAL($.t)" };
            var dates = _instants.Concat(new[] { DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc) }).ToArray();

            foreach (var expression in expressions)
            {
                using var db = new LiteDatabase(":memory:");
                var rows = db.GetCollection("rows");
                // two instants must not share a key, but these two functions give null for the text used first
                var unique = !expression.StartsWith("TO_");
                rows.EnsureIndex("x", expression, unique);
                rows.Insert(dates.Select((x, i) => new BsonDocument { ["_id"] = i, ["t"] = i % 2 == 0 ? x : "later" + i }));
                for (var i = 1; i < dates.Length; i += 2) rows.Update(new BsonDocument { ["_id"] = i, ["t"] = dates[i] }).Should().BeTrue();
                rows.Upsert(rows.FindAll().ToList()).Should().Be(0);
                rows.UpdateMany("{ n: 1 }", "1 = 1").Should().Be(dates.Length);

                int[] Order() => rows.Query().OrderBy(expression).ToEnumerable().Select(x => x["_id"].AsInt32).ToArray();
                void Check()
                {
                    for (var i = 0; i < dates.Length; i++)
                    {
                        var query = rows.Query().Where(BsonExpression.Create(expression + " = " + expression.Replace("$.t", "@0").Replace("$.s", "null"), rows.FindById(i)["t"]));
                        query.GetPlan()["index"]["name"].AsString.Should().Be("x");
                        query.ToEnumerable().Select(x => x["_id"].AsInt32).Should().Equal(new[] { i }, "{0} of {1:o}", expression, dates[i]);
                    }
                }

                Check();
                var order = Order();
                rows.DropIndex("x");
                Order().Should().Equal(order);
                rows.EnsureIndex("x", expression, unique);
                Check();
                Order().Should().Equal(order);
            }
        }

        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void A_vector_index_on_date_parts_gives_the_nearest_rows(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            var hours = Enumerable.Range(0, 24).Select(i => new DateTime(2020, 7, 1, i, 0, 0, DateTimeKind.Utc)).ToArray();
            rows.EnsureIndex("v", BsonExpression.Create("[HOUR($.t), 1]"), new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
            rows.Insert(hours.Take(12).Select((x, i) => new BsonDocument { ["_id"] = i, ["t"] = x }));
            rows.Insert(Enumerable.Range(12, 12).Select(i => new BsonDocument { ["_id"] = i }));
            for (var i = 12; i < 24; i++) rows.Update(new BsonDocument { ["_id"] = i, ["t"] = hours[i] }).Should().BeTrue();

            foreach (var utcDate in new[] { false, true })
            {
                db.UtcDate = utcDate;
                for (var i = 0; i < 24; i++)
                {
                    var hour = utcDate ? i : hours[i].ToLocalTime().Hour;
                    rows.Query().TopKNear(BsonExpression.Create("[HOUR($.t), 1]"), new float[] { hour, 1 }, 1).ToList().Single()["_id"].AsInt32.Should().Be(i);
                }
            }
        }

        [Fact]
        public void An_index_without_date_parts_is_used_with_utc_dates()
        {
            using var local = new LocalZone("Europe/Vienna");
            using var db = new LiteDatabase(":memory:") { UtcDate = true };
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["a"] = "x", ["b"] = "y", ["t"] = _instants[0] });

            foreach (var expression in new[] { "$.a + $.b", "STRING($.a)", "$.t", "{t:$.t}", "HOUR(TO_UTC($.t))", "HOUR(TO_LOCAL($.t))", "FORMAT(TO_UTC($.t), 'HH')", "LOWER('HOUR(' + $.a)" })
            {
                rows.EnsureIndex("index", expression);
                rows.Query().Where(expression + " = 1").GetPlan()["index"]["name"].AsString.Should().Be("index");
                rows.DropIndex("index");
            }
        }

        /// <summary>A loop asks whether a row that it changes ahead stays in the index. The key comes from the stored date.</summary>
        [Theory]
        [InlineData("Europe/Vienna", "HOUR($.t) = 14", false)]
        [InlineData("America/New_York", "HOUR($.t) = 8", false)]
        [InlineData("Europe/Vienna", "$.last = @0", false)]
        [InlineData("Europe/Vienna", "$.last = @0", true)]
        [InlineData("America/New_York", "$.last = @0", false)]
        [InlineData("America/New_York", "$.last = @0", true)]
        [InlineData("Europe/Vienna", "HOUR($.last) = 23", false)]
        public void A_loop_returns_the_rows_that_it_changes_ahead(string zone, string condition, bool utcDate)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:") { UtcDate = utcDate };
            var rows = db.GetCollection("rows");
            var date = new DateTime(2020, 7, 1, 12, 0, 0, DateTimeKind.Utc);
            rows.EnsureIndex("x", condition.Substring(0, condition.IndexOf(" =")));

            foreach (var kind in new[] { DateTimeKind.Utc, DateTimeKind.Local })
            {
                rows.DeleteAll();
                BsonDocument Row(int id, int n) => new BsonDocument
                {
                    ["_id"] = id, ["n"] = n, ["t"] = kind == DateTimeKind.Utc ? date : date.ToLocalTime(), ["last"] = new DateTime(DateTime.MaxValue.Ticks, kind)
                };
                // only a query after a write follows the changes of its own transaction
                db.BeginTrans();
                for (var i = 1; i <= 5; i++) rows.Insert(Row(i, 0));
                var query = rows.Query().Where(BsonExpression.Create(condition, DateTime.MaxValue));
                query.GetPlan()["index"]["name"].AsString.Should().Be("x");
                var found = new List<int>();
                foreach (var row in query.ToEnumerable())
                {
                    if (found.Count == 0)
                        for (var i = 1; i <= 5; i++) rows.Update(Row(i, 1)).Should().BeTrue();
                    found.Add(row["_id"].AsInt32);
                }
                db.Commit();
                found.Should().BeEquivalentTo(new[] { 1, 2, 3, 4, 5 }, "{0} {1}", condition, kind);
            }
        }

        /// <summary>The kind of a date decides whether a sum crosses a change of summer time</summary>
        [Theory]
        [InlineData("$.t + 72000000000 = @0")]
        [InlineData("$.t + 72000000000 BETWEEN @0 AND @0")]
        [InlineData("$.t + 72000000000 IN @1")]
        [InlineData("$.t + 72000000000 = @0 OR $.t + 72000000000 = @2")]
        [InlineData("@0 = $.t + 72000000000")]
        [InlineData("$.t - -72000000000 = @0")]
        public void Sums_with_dates_find_the_same_rows_with_and_without_an_index(string condition)
        {
            using var local = new LocalZone("Europe/Vienna");
            using var db = new LiteDatabase(":memory:") { UtcDate = true };
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("x", condition.Contains("- -") ? "$.t - -72000000000" : "$.t + 72000000000");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["t"] = new DateTime(2020, 3, 29, 0, 30, 0, DateTimeKind.Utc) });
            rows.Insert(new BsonDocument { ["_id"] = 2, ["t"] = 5 });
            var sum = new DateTime(2020, 3, 29, 2, 30, 0, DateTimeKind.Utc);

            rows.Find(BsonExpression.Create(condition, sum, new BsonArray { sum }, sum.AddYears(1))).Select(x => x["_id"].AsInt32).Should().Equal(1);

            // a number cannot match a date, so the index is still good for it
            var number = rows.Query().Where(BsonExpression.Create(condition, 72000000005L, new BsonArray { 72000000005L }, 1));
            number.GetPlan()["index"]["name"].AsString.Should().Be("x");
            number.ToList().Select(x => x["_id"].AsInt32).Should().Equal(2);

            // a date in another condition does not matter
            number.Where(BsonExpression.Create("$.created = null OR $.created > @0", sum)).GetPlan()["index"]["name"].AsString.Should().Be("x");
        }

        [Theory]
        [InlineData("HOUR(TO_UTC($.t + 72000000000))", "HOUR(TO_UTC($.t + 72000000000)) = 2", false)]
        [InlineData("STRING($.t + 72000000000)", "STRING($.t + 72000000000) = STRING(@0)", false)]
        [InlineData("$.t + 72000000000 + 'x'", "$.t + 72000000000 + 'x' = STRING(@0) + 'x'", false)]
        [InlineData("IIF($.t + 72000000000 >= DATETIME_UTC('2020-03-29T02:30:00Z'), 1, 2)", "IIF($.t + 72000000000 >= DATETIME_UTC('2020-03-29T02:30:00Z'), 1, 2) = 1", false)]
        [InlineData("COUNT(FILTER([$.t] => @ + 72000000000 = DATETIME_UTC('2020-03-29T02:30:00Z')))", "COUNT(FILTER([$.t] => @ + 72000000000 = DATETIME_UTC('2020-03-29T02:30:00Z'))) = 1", false)]
        [InlineData("HOUR(TO_UTC($.t) + 72000000000)", "HOUR(TO_UTC($.t) + 72000000000) = 2", true)]
        [InlineData("TO_UTC($.t) + 36000000000 + 36000000000", "TO_UTC($.t) + 36000000000 + 36000000000 = @0", true)]
        [InlineData("$.name + '-' + $.t", "$.name + '-' + $.t = 'a-' + STRING(DATETIME_UTC('2020-03-29T00:30:00Z'))", true)]
        [InlineData("$.name + 'x'", "$.name + 'x' = 'ax' AND $.t + 72000000000 = @0", true)]
        public void Values_made_from_sums_with_dates_find_the_same_rows_with_an_index(string index, string condition, bool used)
        {
            using var local = new LocalZone("Europe/Vienna");
            using var db = new LiteDatabase(":memory:") { UtcDate = true };
            var rows = db.GetCollection("rows");
            var date = new DateTime(2020, 3, 29, 0, 30, 0, DateTimeKind.Utc);
            rows.Insert(new BsonDocument { ["_id"] = 1, ["t"] = date, ["name"] = "a" });
            rows.Insert(new BsonDocument { ["_id"] = 2, ["t"] = date.AddYears(-1).AddHours(5), ["name"] = "b" });
            var query = rows.Query().Where(BsonExpression.Create(condition, date.AddHours(2)));

            query.ToList().Select(x => x["_id"].AsInt32).Should().Equal(1);
            rows.EnsureIndex("x", index);
            query.ToList().Select(x => x["_id"].AsInt32).Should().Equal(1);
            (query.GetPlan()["index"]["name"].AsString == "x").Should().Be(used);
        }

        [Theory]
        [InlineData("$.a = 1 OR $.t + 5 = @0 + 9000000000000000000", 1)]
        [InlineData("$.a = 2 AND $.t + 5 = SUBSTRING('abc', 9)", 0)]
        [InlineData("$.a = 1 OR $.t + 5 = LAST(ITEMS(@1))", 1)]
        [InlineData("$.a = 1 OR $.t + 72000000000 = @0 + 9000000000000000000", 1)]
        public void A_value_that_no_row_needs_does_not_fail_the_plan(string condition, int count)
        {
            using var local = new LocalZone("Europe/Vienna");
            using var db = new LiteDatabase(":memory:") { UtcDate = true };
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("x", "$.t + 72000000000");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["a"] = 1, ["t"] = _instants[0] });

            rows.Count(BsonExpression.Create(condition, _instants[0], new BsonArray())).Should().Be(count);
        }

        [Fact]
        public void Groups_of_sums_with_dates_are_not_split_by_an_index()
        {
            using var local = new LocalZone("Europe/Vienna");
            using var db = new LiteDatabase(":memory:") { UtcDate = true };
            var rows = db.GetCollection("rows");
            var date = new DateTime(2020, 3, 29, 0, 30, 0, DateTimeKind.Utc);
            rows.EnsureIndex("x", "$.t + $.n");
            const long hour = TimeSpan.TicksPerHour;
            rows.Insert(new BsonDocument { ["_id"] = 1, ["t"] = date, ["n"] = 2 * hour });
            rows.Insert(new BsonDocument { ["_id"] = 2, ["t"] = date, ["n"] = hour });
            rows.Insert(new BsonDocument { ["_id"] = 3, ["t"] = date.AddHours(1), ["n"] = hour });

            foreach (var where in new[] { "", " WHERE $.t + $.n > 5" })
                db.Execute("SELECT { k: @key, c: COUNT(*) } FROM rows" + where + " GROUP BY $.t + $.n").ToList().Select(x => x["c"].AsInt32).Should().Equal(1, 2);
        }
    }
}
