using System;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// However a query ends, it gives back its cursor, stops its timer and releases a transaction it created itself.
    /// </summary>
    public class QueryCursorRelease_Tests
    {
        private static readonly Action<LiteEngine>[] Endings =
        {
            engine => Read(engine, Rows(), int.MaxValue).Should().Be(3),
            engine => Read(engine, Rows(), 1).Should().Be(1),
            engine => Read(engine, Rows(), 0).Should().Be(0),
            engine => Read(engine, new Query { ExplainPlan = true }, int.MaxValue).Should().Be(1),
            engine => Read(engine, new Query { Select = BsonExpression.Create("COUNT(*)") }, int.MaxValue).Should().Be(1),
            engine => Read(engine, new Query { ForUpdate = true }, 1).Should().Be(1),
            engine => Read(engine, Rows(), int.MaxValue, "missing").Should().Be(0),
            // refused while planning
            engine => Failure(engine, Where("COUNT(*) = 1")).Should().BeOfType<LiteException>(),
            // fails on the first row
            engine => Failure(engine, FailingAt(1)).Should().BeOfType<ArgumentOutOfRangeException>(),
            // fails after a row was returned
            engine => Failure(engine, FailingAt(2)).Should().BeOfType<ArgumentOutOfRangeException>()
        };

        public static TheoryData<int, bool> Cases()
        {
            var data = new TheoryData<int, bool>();
            for (var i = 0; i < Endings.Length; i++) { data.Add(i, false); data.Add(i, true); }
            return data;
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public void Every_ending_releases_the_cursor_and_its_own_transaction(int ending, bool explicitTransaction)
        {
            using var db = new LiteDatabase(":memory:");
            db.GetCollection("rows").Insert(Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i, ["Text"] = "x" }));
            var engine = QueryPlanCorpus.Engine(db);
            if (explicitTransaction) db.BeginTrans().Should().BeTrue();

            Endings[ending](engine);

            var transactions = engine.GetMonitor().Transactions;
            transactions.Count.Should().Be(explicitTransaction ? 1 : 0);
            transactions.Sum(x => x.OpenCursorCount).Should().Be(0);
            if (explicitTransaction) db.Commit().Should().BeTrue();
            db.GetCollection("rows").Count().Should().Be(3);
        }

        [Fact]
        public void An_open_cursor_is_timed_only_while_it_reads()
        {
            using var db = new LiteDatabase(":memory:");
            db.GetCollection("rows").Insert(Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i, ["Text"] = "x" }));
            var engine = QueryPlanCorpus.Engine(db);

            CursorInfo cursor;
            using (var reader = engine.Query("rows", new Query()))
            {
                reader.Read().Should().BeTrue();
                cursor = engine.GetMonitor().Transactions.Single().OpenCursors.Single();
                cursor.Elapsed.IsRunning.Should().BeFalse("a returned row waits for the caller");
                cursor.Elapsed.ElapsedTicks.Should().BeGreaterThan(0);
                cursor.Fetched.Should().Be(1);
                reader.Read().Should().BeTrue();
                cursor.Fetched.Should().Be(2);
            }
            cursor.Elapsed.IsRunning.Should().BeFalse();
        }

        private static Query Rows() => new Query();

        private static Query Where(string source)
        {
            var query = new Query();
            query.Where.Add(BsonExpression.Create(source));
            return query;
        }

        // The start index is past the end of the text in every row, or first in the second row.
        private static Query FailingAt(int row) =>
            new Query { Select = BsonExpression.Create(row == 1 ? "{ x: SUBSTRING(Text, 9) }" : "{ x: SUBSTRING(Text, _id) }") };

        private static Exception Failure(LiteEngine engine, Query query) =>
            Record.Exception(() => Read(engine, query, int.MaxValue));

        private static int Read(LiteEngine engine, Query query, int limit, string collection = "rows")
        {
            var count = 0;
            using var reader = engine.Query(collection, query);
            while (count < limit && reader.Read()) count++;
            return count;
        }
    }
}
