#if NET8_0_OR_GREATER
using System;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Expressions
{
    /// <summary>
    /// Allocated bytes of queries whose literal value is new every time. Compiling a method allocates several
    /// kilobytes, so the limits lie between the cost with none and the cost with the two that were compiled.
    /// </summary>
    public class ExpressionDeferralAllocation_Tests
    {
        private const int Repeat = 50;

        [Theory]
        [InlineData("EQ", 10_000)]
        [InlineData("Between", 12_000)]
        [InlineData("In", 12_000)]
        public void Building_a_query_with_a_new_value_does_not_pay_for_a_compilation(string query, int limit)
        {
            var next = 610_000_000;
            void Build()
            {
                var value = next++;
                var _ = query == "EQ" ? Query.EQ("Key", value) :
                    query == "In" ? Query.In("Key", value, -value) : Query.Between("Key", value, value + 1);
            }
            Build();

            PerOperation(Build).Should().BeLessThan(limit);
        }

        [Fact]
        public void Finding_a_new_value_through_an_index_does_not_pay_for_a_compilation()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("docs");
            col.Insert(new BsonDocument { ["_id"] = 1, ["Key"] = 1 });
            col.EnsureIndex("Key");
            var next = 616_000_000;
            var found = 0;
            void Find()
            {
                if (col.FindOne(Query.EQ("Key", next++)) != null) found++;
            }
            Find();

            PerOperation(Find).Should().BeLessThan(16_000);
            found.Should().Be(0);
        }

        private static long PerOperation(Action action) => ThreadAllocation.Measure(() =>
        {
            for (var i = 0; i < Repeat; i++) action();
        }) / Repeat;
    }
}
#endif
