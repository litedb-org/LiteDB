using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// An optional filter guards a value that may be missing: <c>to == null || x.At.Date &lt;= to.Value.Date</c>. The
    /// client computes that value when it translates the query, but only a document that needs it may see the failure.
    /// </summary>
    public class LinqGuardedCapture_Tests
    {
        public class Filter
        {
            public DateTime? To;
            public string Text;
            public Level? Level;
            public char? Letter;
            public int? Number;
            public double? Fraction;
            public List<int> Ids;
            public Part Part;
            public DateTime From = new DateTime(2024, 1, 1);
        }

        public class Part
        {
            public int Id = 2;
            public Level Level { get; set; } = Level.Mid;
            public TimeSpan Span = TimeSpan.FromDays(1);
        }

        public class Shape
        {
            private readonly string _name;
            public Func<Filter, Expression<Func<Row, bool>>> Or, And, Bare;

            public Shape(string name, Func<Filter, Expression<Func<Row, bool>>> or, Func<Filter, Expression<Func<Row, bool>>> and,
                Func<Filter, Expression<Func<Row, bool>>> bare)
            {
                _name = name;
                Or = or;
                And = and;
                Bare = bare;
            }

            public override string ToString() => _name;
        }

        private static readonly Shape[] _shapes =
        {
            new Shape("date part", f => x => f.To == null || x.At.Date <= f.To.Value.Date, f => x => f.To != null && x.At.Date <= f.To.Value.Date, f => x => x.At.Date <= f.To.Value.Date),
            new Shape("date part and more", f => x => !f.To.HasValue || x.At < f.To.Value.Date.AddDays(1), f => x => f.To.HasValue && x.At < f.To.Value.Date.AddDays(1), f => x => x.At < f.To.Value.Date.AddDays(1)),
            new Shape("time span", f => x => f.To == null || x.Span > f.To.Value - f.From, f => x => f.To != null && x.Span > f.To.Value - f.From, f => x => x.Span > f.To.Value - f.From),
            new Shape("parsed date part", f => x => f.Text == null || x.At.Date >= DateTime.Parse(f.Text).Date, f => x => f.Text != null && x.At.Date >= DateTime.Parse(f.Text).Date, f => x => x.At.Date >= DateTime.Parse(f.Text).Date),
            new Shape("enum value", f => x => f.Level == null || x.Level == f.Level.Value, f => x => f.Level != null && x.Level == f.Level.Value, f => x => x.Level == f.Level.Value),
            new Shape("enum value on the left", f => x => f.Level == null || f.Level.Value == x.Level, f => x => f.Level != null && f.Level.Value == x.Level, f => x => f.Level.Value == x.Level),
            new Shape("enum Equals", f => x => !f.Level.HasValue || x.Level.Equals(f.Level.Value), f => x => f.Level.HasValue && x.Level.Equals(f.Level.Value), f => x => x.Level.Equals(f.Level.Value)),
            new Shape("enum as number", f => x => f.Level == null || x.Id == Convert.ToInt32(f.Level.Value), f => x => f.Level != null && x.Id == Convert.ToInt32(f.Level.Value), f => x => x.Id == Convert.ToInt32(f.Level.Value)),
            new Shape("char", f => x => f.Letter == null || x.Letter == f.Letter.Value, f => x => f.Letter != null && x.Letter == f.Letter.Value, f => x => x.Letter == f.Letter.Value),
            new Shape("bits", f => x => f.Number == null || x.Id == (f.Number.Value & 3), f => x => f.Number != null && x.Id == (f.Number.Value & 3), f => x => x.Id == (f.Number.Value & 3)),
            new Shape("boolean", f => x => f.Number == null || x.Flag == Convert.ToBoolean(f.Number.Value), f => x => f.Number != null && x.Flag == Convert.ToBoolean(f.Number.Value), f => x => x.Flag == Convert.ToBoolean(f.Number.Value)),
            new Shape("cast to short", f => x => f.Fraction == null || x.Id > (short)f.Fraction.Value, f => x => f.Fraction != null && x.Id > (short)f.Fraction.Value, f => x => x.Id > (short)f.Fraction.Value),
            new Shape("cast to int", f => x => f.Fraction == null || x.Id > (int)f.Fraction.Value, f => x => f.Fraction != null && x.Id > (int)f.Fraction.Value, f => x => x.Id > (int)f.Fraction.Value),
            new Shape("largest of a list", f => x => f.Ids == null || x.Id <= f.Ids.Max(), f => x => f.Ids != null && x.Id <= f.Ids.Max(), f => x => x.Id <= f.Ids.Max()),
            new Shape("field of an object", f => x => f.Part == null || x.Id == f.Part.Id, f => x => f.Part != null && x.Id == f.Part.Id, f => x => x.Id == f.Part.Id),
            new Shape("property of an object", f => x => f.Part == null || x.Level == f.Part.Level, f => x => f.Part != null && x.Level == f.Part.Level, f => x => x.Level == f.Part.Level),
            new Shape("part of a value", f => x => f.Part == null || x.Id > f.Part.Span.TotalDays, f => x => f.Part != null && x.Id > f.Part.Span.TotalDays, f => x => x.Id > f.Part.Span.TotalDays),
            new Shape("element of a list", f => x => f.Ids == null || x.Id == f.Ids.First(), f => x => f.Ids != null && x.Id == f.Ids.First(), f => x => x.Id == f.Ids.First()),
        };

        public static IEnumerable<object[]> Shapes() =>
            from shape in _shapes from indexed in new[] { false, true } select new object[] { shape, indexed };

        [Theory]
        [MemberData(nameof(Shapes))]
        public void A_guard_protects_a_missing_value(Shape shape, bool indexed)
        {
            using var db = Open(indexed, out var rows, out var all);
            var missing = new Filter();
            var given = new Filter { To = new DateTime(2024, 1, 2, 5, 0, 0), Text = "2024-01-02", Level = Level.Mid, Letter = 'b', Number = 2, Fraction = 1.75, Ids = new List<int> { 2 }, Part = new Part() };

            // with and without a value, first translated and from the cache, in both orders
            foreach (var filter in new[] { missing, given, given, missing, missing, given })
            {
                foreach (var predicate in new[] { shape.Or(filter), shape.And(filter) })
                {
                    var expected = all.Where(predicate.Compile()).Select(x => x.Id).ToArray();

                    rows.Find(predicate).Select(x => x.Id).OrderBy(x => x).Should().Equal(expected);
                    rows.Count(predicate).Should().Be(expected.Length);
                }

                var isGiven = filter == given;
                rows.Query().Where(x => isGiven).Where(shape.Bare(filter)).Count()
                    .Should().Be(isGiven ? all.Count(shape.Bare(given).Compile()) : 0);
            }

            rows.DeleteMany(shape.And(missing)).Should().Be(0);
            rows.DeleteMany(shape.Or(missing)).Should().Be(all.Length);
        }

        [Theory]
        [MemberData(nameof(Shapes))]
        public void A_document_that_needs_a_missing_value_is_refused_and_stays(Shape shape, bool indexed)
        {
            using var db = Open(indexed, out var rows, out var all);
            var given = new Filter { To = new DateTime(2024, 1, 2), Text = "2024-01-02", Level = Level.Mid, Letter = 'b', Number = 2, Fraction = 1.75, Ids = new List<int> { 2 }, Part = new Part() };

            for (var i = 0; i < 2; i++)
            {
                // the engine refuses the missing text itself
                rows.Invoking(x => x.DeleteMany(shape.Bare(new Filter()))).Should().Throw<LiteException>()
                    .Where(x => x.ErrorCode == LiteException.INVALID_FORMAT);
                rows.Count(shape.Bare(given)).Should().Be(all.Count(shape.Bare(given).Compile()));
            }

            rows.Count().Should().Be(all.Length);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void An_optional_enum_filter_takes_null(bool asInteger, bool indexed)
        {
            using var db = Open(indexed, out var rows, out var all, asInteger);

            foreach (var level in new Level?[] { null, Level.Mid, null, Level.Mid })
            {
                rows.Count(x => level == null || x.Level == level).Should().Be(level == null ? 3 : 1);
                rows.Count(x => level != null && x.Level == level).Should().Be(level == null ? 0 : 1);
                rows.Count(x => x.Level == level).Should().Be(level == null ? 0 : 1);
                rows.Count(x => x.Level != level).Should().Be(level == null ? 3 : 2);
                rows.Count(x => x.MaybeLevel == level).Should().Be(1);
                rows.Count(x => level == x.MaybeLevel).Should().Be(1);
                rows.Count(x => x.MaybeLevel != level).Should().Be(2);
            }
        }

        [Fact]
        public void The_error_names_the_value_and_its_cause()
        {
            using var db = Open(false, out var rows, out _);
            var filter = new Filter { Ids = new List<int>() };

            rows.Invoking(x => x.Count(row => row.Id <= filter.Ids.Max())).Should().Throw<LiteException>()
                .WithMessage("*Ids.Max()*InvalidOperationException*");
        }

        [Fact]
        public void The_right_side_of_a_coalesce_may_be_missing()
        {
            using var db = Open(false, out var rows, out _);
            var filter = new Filter();
            var from = (DateTime?)new DateTime(2024, 1, 2);

            rows.Count(x => x.At >= (from ?? filter.To.Value.Date)).Should().Be(2);

            from = null;
            rows.Invoking(x => x.Count(row => row.At >= (from ?? filter.To.Value.Date))).Should().Throw<LiteException>();
        }

        private static LiteDatabase Open(bool indexed, out ILiteCollection<Row> rows, out Row[] all, bool asInteger = false)
        {
            var db = new LiteDatabase(":memory:", new BsonMapper { EnumAsInteger = asInteger });
            rows = db.GetCollection<Row>("rows");
            all = Enumerable.Range(1, 3).Select(id => new Row
            {
                Id = id, At = new DateTime(2024, 1, id, 12, 0, 0), Span = TimeSpan.FromDays(id), Level = (Level)(id - 1),
                MaybeLevel = id == 3 ? (Level?)null : (Level)(id - 1), Letter = (char)('a' + id - 1), Flag = id == 2
            }).ToArray();
            rows.Insert(all);

            if (indexed)
            {
                foreach (var name in new[] { "At", "Span", "Level", "MaybeLevel", "Letter", "Flag" }) rows.EnsureIndex(name, "$." + name);
            }

            return db;
        }

        public enum Level { Low, Mid, High }

        public class Row
        {
            public int Id { get; set; }
            public DateTime At { get; set; }
            public TimeSpan Span { get; set; }
            public Level Level { get; set; }
            public Level? MaybeLevel { get; set; }
            public char Letter { get; set; }
            public bool Flag { get; set; }
        }
    }
}
