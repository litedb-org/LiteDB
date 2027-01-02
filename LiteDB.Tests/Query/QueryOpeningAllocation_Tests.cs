#if NET8_0_OR_GREATER
using System;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// Allocated bytes of the steps every query pays for, whatever it reads.
    /// </summary>
    public class QueryOpeningAllocation_Tests
    {
        private const int Rounds = 64;
        private readonly ITestOutputHelper _output;

        public QueryOpeningAllocation_Tests(ITestOutputHelper output) => _output = output;

        // Limits lie between the bytes measured before and after the change, given per case as "before / after" in bytes.
        [Theory]
        [InlineData("Age = @p", 550)] // 752 / 360
        [InlineData("Age > @p AND Name = 'x'", 1300)] // 1792 / 840
        public void Binding_does_not_copy_the_field_set_of_every_node(string source, long limit)
        {
            var template = BsonExpression.Create(source, new BsonDocument { ["p"] = 1 });
            var parameters = new BsonDocument { ["p"] = 2 };

            this.Check("bind " + source, limit, () => template.Bind(parameters));
        }

        [Theory]
        [InlineData("_id = 5", "$", "", 1350)] // 1872 / 840
        [InlineData("Age = 5", "$", "", 1350)] // 1872 / 840
        [InlineData("Age = 5", "{ n: Name }", "Name", 2000)] // 2592 / 1392
        [InlineData("", "$", "", 1050)] // 1504 / 600
        [InlineData("", "Age", "", 1850)] // 2456 / 1224
        public void Planning_allocates_only_the_plan(string where, string select, string order, long limit)
        {
            using var db = QueryPlanCorpus.Open(new[] { "Name", "Age" });
            var query = new Query { Select = select == "$" ? BsonExpression.Root : BsonExpression.Create(select) };
            if (where != "") query.Where.Add(BsonExpression.Create(where));
            if (order != "") query.OrderBy.Add(new QueryOrder(BsonExpression.Create(order), Query.Ascending));

            QueryPlanCorpus.WithSnapshot(db, (snapshot, collation) => this.Check($"plan {where}/{select}/{order}", limit,
                () => new QueryOptimization(snapshot, query, null, collation).ProcessQuery()));
        }

#if !DEBUG
        // Not in a debug build: it writes the text of every query to the log, which allocates more than the wrappers did.
        [Fact]
        public void Opening_a_query_adds_no_wrappers_around_its_rows()
        {
            using var db = new LiteDatabase(":memory:");
            var engine = QueryPlanCorpus.Engine(db);

            // No collection: nothing is planned or read, so only the cost of opening and closing a cursor remains.
            // 2208 before, 1912 after; 1760 and 1464 since a transaction allocates less.
            // 1912 again with the state that dev keeps for caller errors, open rows and reserved names.
            this.Check("open and close", 2000, () => engine.Query("missing", new Query()).Dispose());
        }
#endif

        private void Check(string name, long limit, Action action)
        {
            for (var i = 0; i < Rounds; i++) action(); // caches, lazy state and tiering
            var bytes = ThreadAllocation.Measure(() => { for (var i = 0; i < Rounds; i++) action(); }) / Rounds;
            _output.WriteLine($"{name}: {bytes} B");
            bytes.Should().BeLessThan(limit, name);
        }
    }
}
#endif
