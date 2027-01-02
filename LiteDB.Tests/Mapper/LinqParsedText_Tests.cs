using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// The engine parses text with the culture of the database and answers null for invalid text. Null sorts below every
    /// other value, so a comparison with it selects, and deletes, every document. Text of the query must be valid.
    /// </summary>
    public class LinqParsedText_Tests
    {
        private static readonly Dictionary<string, Func<string, Expression<Func<Row, bool>>>> _parsers = new Dictionary<string, Func<string, Expression<Func<Row, bool>>>>
        {
            ["DateTime.Parse"] = text => x => x.At > DateTime.Parse(text),
            ["DateTime.Parse on the left"] = text => x => DateTime.Parse(text) < x.At,
            ["DateTime.Parse with more"] = text => x => x.At > DateTime.Parse(text).AddHours(1),
            ["DateTime.Parse of a nullable member"] = text => x => x.MaybeAt > DateTime.Parse(text),
            ["DateTime.Parse in a list"] = text => x => x.Dates.Any(date => date > DateTime.Parse(text)),
            ["Convert.ToDateTime"] = text => x => x.At > Convert.ToDateTime(text),
            ["int.Parse"] = text => x => x.Int > int.Parse(text),
            ["int.Parse != "] = text => x => x.Int != int.Parse(text),
            ["long.Parse"] = text => x => x.Long > long.Parse(text),
            ["double.Parse"] = text => x => x.Double > double.Parse(text),
            ["decimal.Parse"] = text => x => x.Decimal > decimal.Parse(text),
            ["Convert.ToInt32"] = text => x => x.Int > Convert.ToInt32(text),
            ["Convert.ToInt64"] = text => x => x.Long > Convert.ToInt64(text),
            ["Convert.ToDouble"] = text => x => x.Double > Convert.ToDouble(text),
            ["Convert.ToDecimal"] = text => x => x.Decimal > Convert.ToDecimal(text),
            ["Convert.ToBoolean"] = text => x => x.Flag != Convert.ToBoolean(text),
            ["Convert.FromBase64String"] = text => x => x.Bytes != Convert.FromBase64String(text),
            ["Guid.Parse"] = text => x => x.Guid != Guid.Parse(text),
            ["new Guid"] = text => x => x.Guid != new Guid(text),
            ["new ObjectId"] = text => x => x.Oid != new ObjectId(text)
        };

        // Convert.ToBoolean(null) is false for the engine and for the CLR
        public static IEnumerable<object[]> Invalid() =>
            from parser in _parsers.Keys
            from text in new[] { "no value", null }
            from indexed in new[] { false, true }
            where text != null || parser != "Convert.ToBoolean"
            select new object[] { parser, text, indexed };

        [Theory]
        [MemberData(nameof(Invalid))]
        public void Invalid_text_is_refused_and_changes_nothing(string parser, string text, bool indexed)
        {
            using var db = Open();
            var rows = Seed(db, indexed);

            // the second round takes the translation from the cache
            for (var i = 0; i < 2; i++)
            {
                var predicate = _parsers[parser](text);
                var actions = new Action[]
                {
                    () => rows.DeleteMany(predicate),
                    () => rows.UpdateMany(x => new Row { Int = 99 }, predicate),
                    () => rows.Count(predicate),
                    () => rows.Exists(predicate),
                    () => rows.Query().Where(predicate).Select(x => x.Id).ToArray()
                };

                foreach (var action in actions)
                {
                    action.Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INVALID_FORMAT)
                        .WithMessage($"*cannot convert {(text == null ? "null" : "\"no value\"")}*");
                }
            }

            rows.Count().Should().Be(3);
            rows.Count(x => x.Int == 99).Should().Be(0);
        }

        [Theory]
        [InlineData("DateTime.Parse", "02.01.2024", 1)]
        [InlineData("DateTime.Parse on the left", "02.01.2024", 1)]
        [InlineData("DateTime.Parse with more", "02.01.2024", 1)]
        [InlineData("DateTime.Parse of a nullable member", "02.01.2024", 1)]
        [InlineData("DateTime.Parse in a list", "02.01.2024", 1)]
        [InlineData("Convert.ToDateTime", "02.01.2024", 1)]
        [InlineData("int.Parse", "1", 2)]
        [InlineData("int.Parse != ", "1", 2)]
        [InlineData("long.Parse", "1", 2)]
        [InlineData("double.Parse", "1,5", 2)]
        [InlineData("decimal.Parse", "1,5", 2)]
        [InlineData("Convert.ToInt32", "1", 2)]
        [InlineData("Convert.ToInt64", "1", 2)]
        [InlineData("Convert.ToDouble", "1,5", 2)]
        [InlineData("Convert.ToDecimal", "1,5", 2)]
        [InlineData("Convert.ToBoolean", "true", 2)]
        [InlineData("Convert.FromBase64String", "AQ==", 2)]
        [InlineData("Guid.Parse", "00000001-0000-0000-0000-000000000000", 2)]
        [InlineData("new Guid", "00000001-0000-0000-0000-000000000000", 2)]
        [InlineData("new ObjectId", "000000010000000000000000", 2)]
        public void Valid_text_is_read_with_the_culture_of_the_database(string parser, string text, int expected)
        {
            foreach (var indexed in new[] { false, true })
            {
                using var db = Open("de-DE");
                var rows = Seed(db, indexed);

                rows.Count(_parsers[parser](text)).Should().Be(expected);
                rows.Invoking(x => x.Count(_parsers[parser]("no value"))).Should().Throw<LiteException>().WithMessage("*'de-DE'*");
                rows.Count(_parsers[parser](text)).Should().Be(expected);
                rows.DeleteMany(_parsers[parser](text)).Should().Be(expected);
            }
        }

        [Fact]
        public void An_index_serves_a_comparison_with_parsed_text()
        {
            using var db = Open();
            var rows = Seed(db, true);
            var text = "2024-01-02";

            var plan = rows.Query().Where(x => x.At > DateTime.Parse(text)).GetPlan();

            plan["index"]["name"].AsString.Should().Be("At");
            plan["index"]["mode"].AsString.Should().StartWith("INDEX SCAN(At > ");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Text_of_the_document_gives_null_for_that_document(bool indexed)
        {
            using var db = Open();
            var rows = Seed(db, indexed);

            // the texts are "1", "no value" and null
            rows.Count(x => int.Parse(x.Text) == 1).Should().Be(1);
            rows.Count(x => Convert.ToInt32(x.Text) > 0).Should().Be(1);
            rows.Count(x => x.Texts.Any(text => int.Parse(text) == 1)).Should().Be(1);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Text_that_the_CLR_does_not_parse_is_not_refused(bool indexed)
        {
            using var db = Open();
            var rows = Seed(db, indexed);
            var from = (DateTime?)new DateTime(2024, 1, 2);

            foreach (var text in new[] { null, "" })
            {
                rows.Count(x => string.IsNullOrEmpty(text) || x.At > DateTime.Parse(text)).Should().Be(3);
                rows.Count(x => !string.IsNullOrEmpty(text) && x.At > DateTime.Parse(text)).Should().Be(0);
                rows.Count(x => x.Int > 1 && !string.IsNullOrEmpty(text) && x.At > DateTime.Parse(text)).Should().Be(0);
                rows.Count(x => x.Int == 1 || (x.Int == 2 && !string.IsNullOrEmpty(text) && x.At > DateTime.Parse(text))).Should().Be(1);
                rows.Count(x => x.At > (string.IsNullOrEmpty(text) ? from.Value : DateTime.Parse(text))).Should().Be(1);
                rows.Count(x => x.At > (from ?? DateTime.Parse(text))).Should().Be(1);
                rows.Count(x => (x.MaybeAt ?? DateTime.Parse("2024-01-01")) > from).Should().Be(1);
                rows.Query().Where(x => !string.IsNullOrEmpty(text)).Where(x => x.At > DateTime.Parse(text)).Count().Should().Be(0);
            }

            string missing = null;
            rows.Count(x => missing == null || x.At > DateTime.Parse(missing)).Should().Be(3);
            rows.Count(x => x.Int > 1 && missing != null && x.At > DateTime.Parse(missing)).Should().Be(0);
            rows.Query().Where(x => missing != null).Where(x => x.At > DateTime.Parse(missing)).Count().Should().Be(0);

            from = null;
            rows.Invoking(x => x.Count(row => row.At > (from ?? DateTime.Parse(missing)))).Should().Throw<LiteException>();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Documents_before_the_first_one_that_needs_the_text_stay_too(bool explicitTransaction)
        {
            using var db = Open();
            var rows = Seed(db, false);
            var text = "no value";

            if (explicitTransaction) db.BeginTrans();

            rows.Invoking(x => x.DeleteMany(row => row.Id == 1 || row.At > DateTime.Parse(text))).Should().Throw<LiteException>();

            db.Rollback();
            rows.Count().Should().Be(3);
        }

        private static LiteDatabase Open(string culture = "en-US") =>
            new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = new System.IO.MemoryStream(), Collation = new Collation(new CultureInfo(culture).LCID, CompareOptions.IgnoreCase) }));

        private static ILiteCollection<Row> Seed(LiteDatabase db, bool indexed)
        {
            var rows = db.GetCollection<Row>("rows");

            for (var id = 1; id <= 3; id++)
            {
                rows.Insert(new Row
                {
                    Id = id, Int = id, Long = id, Double = id, Decimal = id, Flag = id == 1,
                    At = new DateTime(2024, 1, id), MaybeAt = id == 1 ? (DateTime?)null : new DateTime(2024, 1, id),
                    Dates = new List<DateTime> { new DateTime(2024, 1, id) }, Bytes = new[] { (byte)id },
                    Guid = new Guid(id, 0, 0, new byte[8]), Oid = new ObjectId(id.ToString("x8") + new string('0', 16)),
                    Text = id == 1 ? "1" : id == 2 ? "no value" : null, Texts = new List<string> { id.ToString(), "no value" }
                });
            }

            if (!indexed) return rows;

            foreach (var name in new[] { "Int", "Long", "Double", "Decimal", "Flag", "At", "MaybeAt", "Bytes", "Guid", "Oid", "Text" }) rows.EnsureIndex(name, "$." + name);
            rows.EnsureIndex("Dates", "$.Dates[*]");

            return rows;
        }

        public class Row
        {
            public int Id { get; set; }
            public int Int { get; set; }
            public long Long { get; set; }
            public double Double { get; set; }
            public decimal Decimal { get; set; }
            public bool Flag { get; set; }
            public DateTime At { get; set; }
            public DateTime? MaybeAt { get; set; }
            public List<DateTime> Dates { get; set; }
            public byte[] Bytes { get; set; }
            public Guid Guid { get; set; }
            public ObjectId Oid { get; set; }
            public string Text { get; set; }
            public List<string> Texts { get; set; }
        }
    }
}
