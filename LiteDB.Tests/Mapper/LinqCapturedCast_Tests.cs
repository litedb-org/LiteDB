using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// The CLR cuts a fraction and wraps a number that is too large; the engine rounds the first and keeps the second.
    /// A cast of a captured value is computed by the CLR, or <c>DeleteMany(x => x.Day &lt; (int)span.TotalDays)</c>
    /// deletes a document too many.
    /// </summary>
    public class LinqCapturedCast_Tests
    {
        private static readonly double _days = 10.75;
        private static readonly decimal _price = 9.5m;
        private static readonly long _big = 4294967306; // 10 as an int
        private static readonly int _wide = 266;        // 10 as a byte
        private static readonly double? _maybe = 10.75;

        public static IEnumerable<object[]> Casts() => new Expression<Func<Row, bool>>[]
        {
            x => x.Day < (int)_days,
            x => (int)_days > x.Day,
            x => x.Day <= (long)_days,
            x => x.Day == (int)_days + 1,
            x => x.Day == checked((int)_days),
            x => x.Day == (int?)_maybe,
            x => x.Day == (int)_maybe.Value,
            x => x.Day < (int)_price,
            x => x.Day == unchecked((int)_big),
            x => x.Day == unchecked((byte)_wide),
            x => x.Day == unchecked((short)(_big + 1)),
            x => x.Day >= (uint)_days,
            x => x.Fraction == (float)_days,
            x => x.Exact == (decimal)_days,
            // Not as an extension: since C# 14 that is a method with spans, which Native AOT cannot call in Compile below.
            x => Enumerable.Contains(new[] { (int)_days, (int)_price }, x.Day),
            x => x.Days.Any(day => day == (int)_days)
        }.Select(x => new object[] { x });

        [Theory]
        [MemberData(nameof(Casts))]
        public void A_cast_of_a_captured_number_is_the_cast_of_the_CLR(Expression<Func<Row, bool>> predicate)
        {
            foreach (var indexed in new[] { false, true })
            {
                using var db = new LiteDatabase(":memory:");
                var rows = db.GetCollection<Row>();
                var all = Enumerable.Range(8, 5).Select(day => new Row
                {
                    Id = day, Day = day, Fraction = day + 0.75, Exact = day + 0.75m, Days = new List<int> { day }
                }).ToArray();
                rows.Insert(all);
                if (indexed) rows.EnsureIndex(x => x.Day);

                var expected = all.Where(predicate.Compile()).Select(x => x.Id).ToArray();
                expected.Length.Should().BeInRange(1, 4);

                for (var i = 0; i < 2; i++) rows.Find(predicate).Select(x => x.Id).OrderBy(x => x).Should().Equal(expected);

                rows.DeleteMany(predicate).Should().Be(expected.Length);
                rows.FindAll().Select(x => x.Id).Should().Equal(all.Select(x => x.Id).Except(expected));
            }
        }

        [Fact]
        public void A_cached_translation_casts_each_new_value()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>();
            for (var day = 8; day <= 12; day++) rows.Insert(new Row { Id = day, Day = day });

            foreach (var (value, expected) in new[] { (10.75, 2), (8.9, 0), (11.5, 3) })
            {
                var days = value;
                rows.Count(x => x.Day < (int)days).Should().Be(expected);
            }
        }

        [Fact]
        public void A_cast_that_overflows_is_refused_when_a_document_needs_it()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>();
            rows.Insert(new Row { Id = 1, Day = 1 });
            var huge = 1e300;

            rows.Invoking(x => x.DeleteMany(row => row.Day < checked((int)huge))).Should().Throw<LiteException>().WithMessage("*OverflowException*");
            rows.Count(x => huge > 1e200 || x.Day < checked((int)huge)).Should().Be(1);
        }

        [Fact]
        public void A_captured_ulong_finds_the_double_that_it_becomes()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            var id = 76561198000000001UL;
            rows.Insert(new BsonDocument { ["_id"] = 1, ["user"] = (double)id });

            rows.Count(x => x["user"] == (double)id).Should().Be(1);
        }

        [Fact]
        public void A_document_field_compares_with_the_time_of_the_server()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["At"] = DateTime.Now.AddDays(-1) });
            rows.Insert(new BsonDocument { ["_id"] = 2, ["At"] = DateTime.Now.AddDays(1) });

            rows.Find(x => x["At"] < (BsonValue)DateTime.Now).Single()["_id"].AsInt32.Should().Be(1);
        }

        public class Row
        {
            public int Id { get; set; }
            public int Day { get; set; }
            public double Fraction { get; set; }
            public decimal Exact { get; set; }
            public List<int> Days { get; set; } = new List<int>();
        }
    }
}
