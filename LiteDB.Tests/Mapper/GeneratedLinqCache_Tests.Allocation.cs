#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Linq.Expressions;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Tests.Mapper
{
    public partial class GeneratedLinqCache_Tests
    {
        private readonly ITestOutputHelper _output;

        public GeneratedLinqCache_Tests(ITestOutputHelper output) => _output = output;

        // Bytes per call before and after the cache are given as "before / after"; the limit lies between them.
        [Theory]
        [InlineData("number", 2000)] // 4026 / 696
        [InlineData("text", 2500)] // 4926 / 888
        [InlineData("range", 4000)] // 8282 / 1256
        [InlineData("member", 800)] // 1714 / 240
        [InlineData("compiled", 2500)] // 5127 / 864
        public void Repeated_queries_do_not_pay_for_translation(string shape, long limit)
        {
            const int rounds = 64;
            var mapper = Mapper();
            int low = 5, high = 9;
            var name = "Ada";
            var source = new Source();
            // Building the expression tree is the caller's cost and stays outside the measurement.
            LambdaExpression query =
                shape == "number" ? (Expression<Func<Row, bool>>)(x => x.Score == low) :
                shape == "text" ? (Expression<Func<Row, bool>>)(x => x.Name.StartsWith(name)) :
                shape == "range" ? (Expression<Func<Row, bool>>)(x => x.Score >= low && x.Score < high) :
                shape == "member" ? (Expression<Func<Row, string>>)(x => x.Name) :
                (Expression<Func<Row, bool>>)(x => x.Score == source.Values.First());
            void Translate() => mapper.GetGeneratedExpression(query, query.ReturnType == typeof(bool));

            for (var i = 0; i < rounds; i++) Translate();
            var bytes = ThreadAllocation.Measure(() => { for (var i = 0; i < rounds; i++) Translate(); }) / rounds;
            _output.WriteLine($"{shape}: {bytes} B");
            bytes.Should().BeLessThan(limit, shape);
        }

        [Theory]
        [InlineData("enum")]
        [InlineData("ordinal")]
        [InlineData("index")]
        public void Queries_the_cache_cannot_serve_cost_no_more_than_a_translation(string shape)
        {
            const int rounds = 64;
            var mapper = Mapper();
            var state = State.Ready;
            var name = "Ada";
            var index = 5;
            LambdaExpression query =
                shape == "enum" ? (Expression<Func<Row, bool>>)(x => x.State == state) :
                shape == "ordinal" ? (Expression<Func<Row, bool>>)(x => x.Name.Equals(name, StringComparison.Ordinal)) :
                (Expression<Func<Row, bool>>)(x => x.Values[index] == 1);
            long Bytes(Action action)
            {
                for (var i = 0; i < rounds; i++) action();
                return Least(() => { for (var i = 0; i < rounds; i++) action(); }) / rounds;
            }

            var direct = Bytes(() => Direct(mapper, query));
            var cached = Bytes(() => mapper.GetGeneratedExpression(query, true));
            _output.WriteLine($"{shape}: {direct} B direct, {cached} B through the cache");
            // Runtime tables that grow while the test runs leave a few bytes; recording a translation adds over 300.
            cached.Should().BeLessThan(direct + 100, shape);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Cached_queries_do_not_expand_new_expression_trees(bool generated)
        {
            const int rounds = 64;
            var mapper = Mapper();
            // Applications build a new tree per call, and the first read of its parameter list allocates that list.
            // If that still costs something after a translation, the translation has not read it.
            foreach (var build in new Func<LambdaExpression>[] { () => Score(5), () => Named("Ada"), () => Column() })
            {
                void Translate(LambdaExpression query)
                {
                    if (generated) mapper.GetGeneratedExpression(query, query is Expression<Func<Row, bool>>);
                    else if (query is Expression<Func<Row, bool>> predicate) mapper.GetExpression(predicate);
                    else mapper.GetExpression((Expression<Func<Row, string>>)query);
                }
                long Bytes(Action action)
                {
                    for (var i = 0; i < rounds; i++) action();
                    return Least(() => { for (var i = 0; i < rounds; i++) action(); }) / rounds;
                }

                var translated = Bytes(() => Translate(build()));
                var expanded = Bytes(() =>
                {
                    var query = build();
                    Translate(query);
                    GC.KeepAlive(query.Parameters);
                });
                _output.WriteLine($"generated {generated}, {build()}: {translated} B, {expanded} B with the parameter list");
                var list = 7 * IntPtr.Size; // 56 bytes, or 28 in a 32-bit process
                (expanded - translated).Should().BeGreaterThan(list / 2, "{0} must leave the {1} bytes of the list unspent", build(), list);
            }
        }

        // For comparing two amounts: a background collection that other tests start can add kilobytes to one window.
        private static long Least(Action action) => Enumerable.Range(0, 10).Min(_ => ThreadAllocation.Measure(action));

        private static Expression<Func<Row, bool>> Named(string name) => x => x.Name == name;
        private static Expression<Func<Row, string>> Column() => x => x.Name;
    }
}
#endif
