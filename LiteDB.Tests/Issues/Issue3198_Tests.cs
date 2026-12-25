using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// The optimizer drops constant operands of AND and OR and builds a new predicate from the others. An operand
    /// was compiled again under its own text, so the original function found the new one in the delegate cache and the
    /// two called each other until the process ended with a stack overflow.
    /// On the broken engine most of these tests end the test host instead of failing one by one.
    /// A rebuilt filter could also get the text, and with it the cached function, of a different filter.
    /// </summary>
    public class Issue3198_Tests
    {
        private const string Bare = "LENGTH(b) = 2 OR c = 1";

        [Fact]
        public void The_reported_filter_returns_its_rows()
        {
            using var db = new LiteDatabase(":memory:");
            var c = db.GetCollection("c");
            c.Insert(new BsonDocument { ["_id"] = 1, ["a"] = 1, ["b"] = "xy", ["c"] = 1 });
            c.Insert(new BsonDocument { ["_id"] = 2, ["a"] = 5, ["b"] = "xy", ["c"] = 1 });
            c.Insert(new BsonDocument { ["_id"] = 3, ["a"] = 5, ["b"] = "x", ["c"] = 1 });

            c.Count("(a = 1 OR LENGTH(b) = 2) AND (c = 1 OR false)").Should().Be(2);
        }

        // Each case has a number of its own: the delegate cache is process-wide and keyed by text, and the fault
        // needs an operand that was not executed before.
        [Theory]
        [InlineData("(a = 1 OR LENGTH(b) = 2 OR a = 9001) AND (c = 1 OR false)")]
        [InlineData("(a = 1 OR LENGTH(b) = 2 OR a = 9002) AND (c = 1 AND true)")]
        [InlineData("(c = 1 OR false) AND (a = 1 OR LENGTH(b) = 2 OR a = 9003)")]
        [InlineData("((a = 1 OR LENGTH(b) = 2 OR a = 9004) = true) AND (c = 1 OR false)")]
        [InlineData("(((a = 1 OR LENGTH(b) = 2 OR a = 9005) AND (c = 1 OR false)) OR false) AND (a < 100 AND true)")]
        public void Every_way_to_run_the_filter_agrees(string filter)
        {
            using var db = CreateRows();
            var rows = db.GetCollection("rows");
            var expected = Rows().Where(x => (x.A == 1 || x.B.Length == 2) && x.C == 1).Select(x => x.Id).ToArray();

            for (var pass = 0; pass < 2; pass++)
            {
                rows.Find(filter).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(expected);
                rows.Count(filter).Should().Be(expected.Length);
                rows.Exists(filter).Should().BeTrue();
                db.Execute("SELECT $ FROM rows WHERE " + filter).ToEnumerable().Count().Should().Be(expected.Length);
                rows.EnsureIndex("a");
                rows.EnsureIndex("c");
            }

            rows.UpdateMany("{ seen: true }", filter).Should().Be(expected.Length);
            rows.DeleteMany(filter).Should().Be(expected.Length);
            rows.Count(filter).Should().Be(0);
            rows.Count().Should().Be(Rows().Count() - expected.Length);
        }

        [Fact]
        public void An_operand_runs_on_its_own_after_a_rebuilt_filter_used_it()
        {
            using var db = CreateRows();
            var rows = db.GetCollection("rows");
            const string operand = "(a = 2 OR LENGTH(b) = 3 OR a = 9101)";
            var expected = Rows().Count(x => (x.A == 2 || x.B.Length == 3) && x.C == 1);

            // The rebuilt filter is the first to run the operand, so what it leaves in the cache serves the others.
            rows.Count(operand + " AND (c = 1 OR false)").Should().Be(expected);
            rows.Count(operand).Should().Be(Rows().Count(x => x.A == 2 || x.B.Length == 3));
            rows.Count(operand + " AND (c = 1 OR false)").Should().Be(expected);
            rows.Count(operand + " AND (c = 1 AND true)").Should().Be(expected);
        }

        [Fact]
        public void Linq_filters_with_captured_flags_are_rebuilt_safely()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>("rows");
            rows.InsertBulk(Rows());

            foreach (var any in new[] { false, true, false })
            foreach (var a in new[] { 1, 3 })
            {
                var expected = Rows().Count(x => (x.A == a || x.B.Length == 2) && (x.C == 1 || any));
                rows.Count(x => (x.A == a || x.B.Length == 2) && (x.C == 1 || any)).Should().Be(expected);
            }
        }

        [Fact]
        public void Parameters_of_one_caller_never_reach_another()
        {
            using var db = CreateRows();
            var rows = db.GetCollection("rows");
            const string filter = "(a = @a OR LENGTH(b) = @n) AND (c = @c OR @any)";
            var template = BsonExpression.Create(filter, Values(0, 0, 0, false));

            void Check(int i)
            {
                var a = i % 5;
                var n = i % 4;
                var c = i % 2;
                var any = i % 3 == 0;
                var expected = Rows().Count(x => (x.A == a || x.B.Length == n) && (x.C == c || any));
                var values = Values(a, n, c, any);
                rows.Count(filter, values).Should().Be(expected);
                rows.Count(template.Bind(values)).Should().Be(expected);
                (values == Values(a, n, c, any)).Should().BeTrue();

                // Below an OR the rebuilt predicate itself runs, not only its operands.
                var z = (i + 2) % 5;
                var nested = Values(a, n, c, false);
                nested["z"] = z;
                rows.Count("(" + filter + ") OR a = @z", nested).Should()
                    .Be(Rows().Count(x => ((x.A == a || x.B.Length == n) && x.C == c) || x.A == z));
            }

            Parallel.For(0, 400, new ParallelOptions { MaxDegreeOfParallelism = 8 }, Check);
            // One after the other: A, B and A again.
            foreach (var i in new[] { 1, 2, 1, 6, 1 }) Check(i);
            (template.Parameters == Values(0, 0, 0, false)).Should().BeTrue();
        }

        [Fact]
        public void Short_circuits_and_errors_stay_those_of_the_filter()
        {
            using var db = CreateRows();
            var rows = db.GetCollection("rows");

            // SUBSTRING fails for every row, so it must not run where the other operand already decides.
            rows.Count("(a >= 0 OR SUBSTRING(b, 9201) = 'x') AND (c = 1 OR false)")
                .Should().Be(Rows().Count(x => x.C == 1));
            // The same in the rebuilt predicate itself, which runs below an OR.
            rows.Count("((a < 0 OR a = 9203) AND (SUBSTRING(b, 9203) = 'x' OR false)) OR c = 1")
                .Should().Be(Rows().Count(x => x.C == 1));
            Action reached = () => rows.Count("(a < 0 OR SUBSTRING(b, 9202) = 'x') AND (c = 1 OR false)");
            reached.Should().Throw<ArgumentOutOfRangeException>();
            reached.Should().Throw<ArgumentOutOfRangeException>();
        }

        // Without its constant, "(y OR z OR false)" is "y OR z". Below AND it needs the parentheses: "x AND y OR z"
        // is another filter, and whichever ran first decided what both returned.
        [Theory]
        [InlineData(true, false, Bare, "({0} OR false)", 9301)]
        [InlineData(false, false, Bare, "({0} OR false)", 9302)]
        [InlineData(true, false, Bare, "(({0} OR false) = true)", 9303)]
        [InlineData(false, true, Bare, "({0} OR false)", 9304)]
        [InlineData(true, true, Bare, "(({0} OR false) = true)", 9305)]
        [InlineData(true, false, Bare, "true = ({0} OR false)", 9306)]
        // Starts and ends with a parenthesis, but not with a pair.
        [InlineData(true, false, "(LENGTH(b) = 2 OR a = 9307) OR (c = 1 OR a = 9307)", "({0} OR false)", 9307)]
        // A control: this operand keeps its parentheses without help.
        [InlineData(false, false, Bare, "(false OR {0} OR 1 = 0)", 9308)]
        public void A_rebuilt_filter_does_not_take_the_text_of_another(bool rebuiltFirst, bool groupLeft, string or, string format, int unique)
        {
            using var db = CreateRows();
            var rows = db.GetCollection("rows");
            var group = string.Format(format, or);
            var head = $"(LENGTH(b) < {unique} AND a < 2)";
            var rebuilt = (groupLeft ? $"({group} AND {head})" : $"({head} AND {group})") + $" OR LENGTH(b) = {unique}";
            var flat = groupLeft ? $"({or} AND {head})" : $"({head} AND {or})";
            var onlyRebuilt = Rows().Count(x => x.A < 2 && (x.B.Length == 2 || x.C == 1));
            var onlyFlat = groupLeft
                ? Rows().Count(x => x.B.Length == 2 || (x.C == 1 && x.A < 2))
                : Rows().Count(x => (x.A < 2 && x.B.Length == 2) || x.C == 1);
            onlyRebuilt.Should().BeLessThan(onlyFlat);

            if (rebuiltFirst) rows.Count(rebuilt).Should().Be(onlyRebuilt);
            rows.Count(flat).Should().Be(onlyFlat);
            rows.DeleteMany(rebuilt).Should().Be(onlyRebuilt);
        }

        [Fact]
        public void A_rebuilt_filter_compares_with_the_collation_of_the_database()
        {
            using var db = new LiteDatabase("filename=:memory:;collation=en-US/IgnoreCase");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["b"] = "XY", ["c"] = 1 });
            rows.Insert(new BsonDocument { ["_id"] = 2, ["b"] = "Z", ["c"] = 1 });

            // LENGTH keeps the filter from the evaluator of simple comparisons, which does not run the function.
            rows.Count("((b = 'xy' OR LENGTH(b) = 9401) AND (c = 1 OR false)) OR c = 9401").Should().Be(1);
        }

        internal static BsonDocument Values(int a, int n, int c, bool any) =>
            new BsonDocument { ["a"] = a, ["n"] = n, ["c"] = c, ["any"] = any };

        internal static LiteDatabase CreateRows()
        {
            var db = new LiteDatabase(":memory:");
            db.GetCollection("rows").InsertBulk(Rows().Select(x =>
                new BsonDocument { ["_id"] = x.Id, ["a"] = x.A, ["b"] = x.B, ["c"] = x.C }));
            return db;
        }

        internal static IEnumerable<Row> Rows() => Enumerable.Range(1, 40)
            .Select(i => new Row { Id = i, A = i % 5, B = new string('x', i % 4), C = i / 2 % 2 });

        public class Row
        {
            public int Id { get; set; }
            public int A { get; set; }
            public string B { get; set; }
            public int C { get; set; }
        }
    }
}
