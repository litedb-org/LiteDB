using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// A path, an operator or a function that does not fit the stored value gives null, and null sorts below every other
    /// value. A query that contains one must be refused, or it selects, and deletes, the wrong documents.
    /// </summary>
    public class LinqUnsupported_Tests
    {
        private static readonly TimeSpan _hour = TimeSpan.FromHours(1);

        // `x.MaybeWeight ?? 1m` makes an expression tree with this delegate, which Native AOT only has if code names it.
        private static readonly Func<Weight, decimal> _conversion = weight => weight;

        public static IEnumerable<object[]> Refused()
        {
            GC.KeepAlive(_conversion);
            var start = new DateTime(2024, 1, 1);
            var numbers = new Dictionary<string, int> { ["a"] = 1 };

            return new Expression<Func<Row, bool>>[]
            {
                // the length of a time span
                x => (DateTime.Now - x.Created).TotalDays < 30,
                x => (start - x.Created).TotalDays < 30,
                x => (x.Created - x.Closed).Value.Days < 30,
                x => x.Created - start < _hour,
                x => x.Created - start != _hour,
                x => x.Offset - x.Offset < _hour,
                x => x.Length < DateTime.Now - start,
                x => x.Rows.Any(r => (start - r.Created).TotalDays < 30),

                // members of a type that is stored as one value
                x => x.Length.TotalHours < 2,
                x => x.Length.Ticks < 2,
                x => x.Pause.Value.TotalHours < 2,
                x => (x.Flag ? x.Length : x.Pause.Value).TotalHours < 2,
                x => x.Rows.Any(r => r.Length.TotalHours < 2),
                x => x.Lengths.Any(length => length.TotalHours < 2),
                x => x.Offset.Year < 2000,
                x => x.Offset.UtcDateTime < start,
                x => ((DateTimeOffset)x.Created).Year < 2000,
                x => x.Address.Host != "host",

                // elements of text, bytes and dictionaries
                x => x.Name.First() != 'a',
                x => x.Name.Count() < 2,
                x => x.Name.Any(c => c == 'a') == false,
                x => !Enumerable.Contains(x.Name, 'a'),
                x => x.Bytes[0] < 2,
                x => x.Bytes.First() < 2,
                x => x.Bytes.ElementAt(1) < 2,
                x => x.Numbers.First().Value < 2,
                x => x.Numbers.Any(pair => pair.Value == 9) == false,
                x => x.Numbers.All(pair => pair.Value > 9),
                x => x.Numbers.Sum(pair => pair.Value) < 2,
                x => x.MoreNumbers.Max(pair => pair.Value) < 2,
                x => x.Texts[5] != "five",
                x => numbers.Any(pair => pair.Value == x.Number) == false,

                // conversions without a function
                x => (short)x.Double < 7,
                x => (uint)x.Double < 7,
                x => (byte)x.Decimal < 7,
                x => x.Letter < 'c',
                x => x.Letter + 1 < 99,
                x => (int)x.Letter + x.Number < 99,
                x => x.Rows.Select(r => (int)r.Level).Contains(2),
                x => (x.MaybeLetter ?? 97) < 99,
                x => Convert.ToInt32(x.Letter) < 99,
                x => Convert.ToInt32(x.Flag) < 1,
                x => Convert.ToInt32(x.Level) < 1,
                x => !Convert.ToBoolean(x.Number),
                x => x.Number < Convert.ToInt32(x.Name, 16),

                // operators of the application and of integers
                x => (x.Price + x.Price).Amount < 1,
                x => (decimal)x.Price < 1,
                x => (x.MaybeWeight ?? 1m) < 2,
                x => (x.Number & 4) != 4,
                x => (x.Number | 4) != 4
            }.Select(x => new object[] { x });
        }

        [Theory]
        [MemberData(nameof(Refused))]
        public void A_query_that_the_engine_cannot_compute_is_refused_and_deletes_nothing(Expression<Func<Row, bool>> predicate)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>();

            rows.Insert(Row.Create(1));
            rows.Insert(Row.Create(2));

            for (var i = 0; i < 2; i++)
            {
                rows.Invoking(x => x.DeleteMany(predicate)).Should().Throw<NotSupportedException>(predicate.ToString());
                rows.Invoking(x => x.Find(predicate).ToArray()).Should().Throw<NotSupportedException>(predicate.ToString());
            }

            rows.Count().Should().Be(2);
        }

        public static IEnumerable<object[]> Answered()
        {
            var start = new DateTime(2024, 1, 1);
            var end = start.AddHours(1);
            var letter = 'b';
            char? noLetter = null;
            var number = 2;
            var numbers = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 };
            var money = new Money { Amount = 1 };

            return new Expression<Func<Row, bool>>[]
            {
                // the client computes what does not depend on the document
                x => x.Length > end - start,
                x => x.Length < (end - start) + (end - start),
                x => x.Number > (end - start).TotalHours,
                x => x.Levels.Contains((Level)number),
                x => x.Number < numbers.Count,
                x => x.Double > (double)(decimal)money,

                // text that the compiler compares as numbers
                x => x.Letter == 'b',
                x => x.Letter != 'b',
                x => letter == x.Letter,
                x => x.MaybeLetter == 'b',
                x => x.MaybeLetter == noLetter,
                x => x.MaybeLetter != null,
                x => x.Letter == x.MaybeLetter,
                x => (int)x.Level == 2,
                x => 2 != (int)x.Level,
                x => x.Level == (Level)number,
                x => (int)(Level)x.Number == 2,

                x => x.Numbers.Count > 1,
                x => x.Numbers.Count() > 1,
                x => x.Numbers.Any(),
                x => x.MoreNumbers.Count > 1,
                x => x.Bytes.Length == 2,
                x => (int)x.Float == 2,
                x => (int?)x.MaybeDouble == 2,
                x => (long)x.Double == 2,
                x => (x.MaybeNumber ?? 5L) == 5,
                x => checked((int)x.Double) == 2,
                x => x.Created - _hour > start,
                x => x.Length + _hour > _hour + _hour,
                x => Convert.ToInt32(x.Text) == 2,
                x => x.Created > start.AddDays(-30)
            }.Select(x => new object[] { x });
        }

        [Theory]
        [MemberData(nameof(Answered))]
        public void A_query_that_is_not_refused_answers_like_the_CLR(Expression<Func<Row, bool>> predicate)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>();
            var stored = Enumerable.Range(1, 3).Select(Row.Create).ToArray();

            rows.Insert(stored);

            var expected = stored.Where(predicate.Compile()).Select(x => x.Id).ToArray();

            // only the id is read back: Native AOT on .NET 8 cannot build the dictionaries of a row by reflection
            for (var i = 0; i < 3; i++) rows.Query().Where(predicate).Select(x => x.Id).ToArray().Should().Equal(expected, predicate.ToString());
        }

        // C# 14 searches an array through a span. Native AOT cannot run that in Compile(), so the counts are written out.
        [Fact]
        public void An_array_member_is_searched_for_a_value_that_the_client_computes()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>();
            var level = Level.High;
            var flags = 6;

            rows.Insert(new[] { Row.Create(1), Row.Create(2), Row.Create(3) });

            rows.Count(x => x.Ints.Contains((int)level)).Should().Be(1);
            rows.Count(x => x.Ints.Contains(flags & 3)).Should().Be(1);
            rows.Count(x => x.Bytes.Contains((byte)1)).Should().Be(1);
        }

        [Fact]
        public void A_captured_time_span_is_computed_again_for_each_query()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>();
            var start = new DateTime(2024, 1, 1);
            var end = start;

            rows.Insert(new[] { Row.Create(1), Row.Create(2), Row.Create(3) });

            for (var hours = 0; hours < 4; hours++)
            {
                end = start.AddHours(hours);
                rows.Count(x => x.Length > end - start).Should().Be(3 - hours);
            }
        }

        [Fact]
        public void A_new_array_with_a_length_is_no_element()
        {
            var mapper = new BsonMapper();
            var expression = mapper.GetExpression<Row, int[]>(x => x.Ints ?? new int[0]);

            expression.ExecuteScalar(new BsonDocument()).AsArray.Count.Should().Be(0);
        }

        [Fact]
        public void A_registered_converter_decides_which_members_and_operators_its_type_has()
        {
            var mapper = new BsonMapper();

            mapper.RegisterType<DateTimeOffset>(x => new BsonDocument { ["Year"] = x.Year }, x => new DateTimeOffset(x["Year"], 1, 1, 0, 0, 0, TimeSpan.Zero));
            mapper.RegisterType<DateTime>(x => x.Ticks, x => new DateTime(x.AsInt64));
            mapper.RegisterType<Money>(x => x.Amount, x => new Money { Amount = x.AsDecimal });
            mapper.RegisterType<char>(x => (int)x, x => (char)x.AsInt32);

            using var db = new LiteDatabase(":memory:", mapper);
            var rows = db.GetCollection<Row>();
            var start = new DateTime(2024, 1, 1);
            var money = new Money { Amount = 1 };

            rows.Insert(new[] { Row.Create(1), Row.Create(2), Row.Create(3) });

            rows.Count(x => x.Offset.Year == 2002).Should().Be(1);
            rows.Count(x => x.Created - start < TimeSpan.FromDays(3)).Should().Be(2);
            rows.Count(x => x.Price + money > money).Should().Be(3);
            rows.Count(x => x.Letter < 'c').Should().Be(2);
        }

        public enum Level { Low = 1, Mid = 2, High = 3 }

        public class Money
        {
            public decimal Amount { get; set; }

            public static Money operator +(Money left, Money right) => new Money { Amount = left.Amount + right.Amount };
            public static bool operator >(Money left, Money right) => left.Amount > right.Amount;
            public static bool operator <(Money left, Money right) => left.Amount < right.Amount;
            public static explicit operator decimal(Money value) => value.Amount;
        }

        public struct Weight
        {
            public decimal Grams { get; set; }

            public static implicit operator decimal(Weight value) => value.Grams;
        }

        public class Child
        {
            public DateTime Created { get; set; }
            public TimeSpan Length { get; set; }
            public Level Level { get; set; }
        }

        public class Row
        {
            public int Id { get; set; }
            public DateTime Created { get; set; }
            public DateTime? Closed { get; set; }
            public DateTimeOffset Offset { get; set; }
            public TimeSpan Length { get; set; }
            public TimeSpan? Pause { get; set; }
            public List<TimeSpan> Lengths { get; set; }
            public Uri Address { get; set; }
            public string Name { get; set; }
            public string Text { get; set; }
            public char Letter { get; set; }
            public char? MaybeLetter { get; set; }
            public byte[] Bytes { get; set; }
            public bool Flag { get; set; }
            public int Number { get; set; }
            public int? MaybeNumber { get; set; }
            public double Double { get; set; }
            public double? MaybeDouble { get; set; }
            public float Float { get; set; }
            public decimal Decimal { get; set; }
            public Level Level { get; set; }
            public Money Price { get; set; }
            public Weight? MaybeWeight { get; set; }
            public int[] Ints { get; set; }
            public List<Level> Levels { get; set; }
            public List<Child> Rows { get; set; }
            public Dictionary<string, int> Numbers { get; set; }
            public IDictionary<string, int> MoreNumbers { get; set; }
            public Dictionary<int, string> Texts { get; set; }

            // 1, 2 and 3 differ in every member that a query of this class reads
            public static Row Create(int id) => new Row
            {
                Id = id,
                Created = new DateTime(2024, 1, 1).AddDays(id),
                Closed = id == 1 ? (DateTime?)null : new DateTime(2024, 2, 1),
                Offset = new DateTimeOffset(2000 + id, 6, 1, 0, 0, 0, TimeSpan.Zero),
                Length = TimeSpan.FromHours(id),
                Pause = id == 1 ? (TimeSpan?)null : TimeSpan.FromHours(id),
                Lengths = new List<TimeSpan> { TimeSpan.FromHours(id) },
                Address = new Uri("http://host/" + id),
                Name = new string('a', id),
                Text = id.ToString(),
                Letter = (char)('a' + id - 1),
                MaybeLetter = id == 1 ? (char?)null : (char)('a' + id - 1),
                Bytes = new[] { (byte)id, (byte)(id + 1) },
                Flag = id == 2,
                Number = id,
                MaybeNumber = id == 1 ? (int?)null : id,
                Double = id,
                MaybeDouble = id == 1 ? (double?)null : id,
                Float = id,
                Decimal = id,
                Level = (Level)id,
                Price = new Money { Amount = id },
                MaybeWeight = id == 1 ? (Weight?)null : new Weight { Grams = id },
                Ints = new[] { id },
                Levels = new List<Level> { (Level)id },
                Rows = new List<Child> { new Child { Created = new DateTime(2024, 1, 1).AddDays(id), Length = TimeSpan.FromHours(id), Level = (Level)id } },
                Numbers = Enumerable.Range(0, id - 1).ToDictionary(x => "n" + x),
                MoreNumbers = Enumerable.Range(0, id).ToDictionary(x => "n" + x),
                Texts = new Dictionary<int, string> { [5] = "five" }
            };
        }
    }
}
