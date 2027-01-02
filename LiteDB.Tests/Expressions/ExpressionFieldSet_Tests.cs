using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.QueryTest;
using Xunit;

namespace LiteDB.Tests.Expressions
{
    /// <summary>
    /// Bound expressions share one field set. A caller reading the public property must never reach it.
    /// </summary>
    public class ExpressionFieldSet_Tests
    {
        private static readonly FieldInfo CallerFields = typeof(BsonExpression)
            .GetField("_callerFields", BindingFlags.Instance | BindingFlags.NonPublic);

        [Fact]
        public void A_caller_changes_only_its_own_expression()
        {
            var source = "FieldSetOwn > @p AND FieldSetOther = 1";
            Create(source); // the second and later parses come from the cached template
            var first = Create(source);
            var second = Create(source);
            var bound = first.Bind(new BsonDocument { ["p"] = 3 });

            foreach (var node in Nodes(first))
            {
                node.Fields.Clear();
                node.Fields.Add("Injected");
            }

            foreach (var untouched in new[] { second, bound, Create(source) })
            {
                untouched.Fields.Should().Equal("FieldSetOwn", "FieldSetOther");
                untouched.Left.Fields.Should().Equal("FieldSetOwn");
                untouched.Left.Right.Fields.Should().BeEmpty();
                untouched.Right.Fields.Should().Equal("FieldSetOther");
            }
        }

        [Fact]
        public void Linq_expressions_from_the_cache_do_not_share_a_callers_change()
        {
            var mapper = new BsonMapper();
            BsonExpression Translate(int value) => mapper.GetExpression<Row, bool>(x => x.Age > value && x.Name == "x");
            Translate(1);
            var first = Translate(2);
            foreach (var node in Nodes(first)) node.Fields.Clear();

            Translate(3).Fields.Should().Equal("Age", "Name");
            Translate(3).Left.Fields.Should().Equal("Age");
        }

        [Fact]
        public void A_callers_change_keeps_applying_to_its_expression_and_to_later_bindings()
        {
            var expression = Create("Age > @p");
            expression.Fields.Should().BeSameAs(expression.Fields);
            expression.Fields.Add("Extra");
            var bound = expression.Bind(new BsonDocument { ["p"] = 1 });
            expression.Fields.Add("Late");

            expression.Fields.Should().Equal("Age", "Extra", "Late");
            bound.Fields.Should().Equal("Age", "Extra");
            bound.Fields.Remove("AGE").Should().BeTrue("field names ignore case");
            expression.Fields.Should().Contain("Age");

            var constant = Create("1");
            constant.IsValue.Should().BeTrue();
            constant.Fields.Add("Age");
            constant.IsValue.Should().BeFalse();
        }

        [Fact]
        public void Composed_expressions_do_not_share_a_callers_change()
        {
            var left = Create("Age > 1");
            left.Fields.Add("Extra");
            var both = Query.And(left, Create("Name = 'x'"));
            var grouped = BsonExpressionFactory.Group(left);
            both.Fields.Add("Both");
            grouped.Fields.Add("Grouped");
            left.Fields.Add("Late");

            left.Fields.Should().Equal("Age", "Extra", "Late");
            grouped.Fields.Should().Equal("Age", "Extra", "Grouped");
            both.Fields.Should().Contain("Both").And.NotContain("Late").And.NotContain("Grouped");
        }

        [Fact]
        public void Concurrent_first_reads_agree_and_never_reach_concurrent_bindings()
        {
            for (var round = 0; round < 200; round++)
            {
                var expression = Create("Age > @p").Bind(new BsonDocument { ["p"] = 1 });
                var sibling = expression.Bind(new BsonDocument { ["p"] = 2 });
                var reads = new HashSet<string>[4];
                var bindings = new BsonExpression[4];
                Parallel.For(0, 8, i =>
                {
                    if (i % 2 == 0) reads[i / 2] = expression.Fields;
                    else bindings[i / 2] = expression.Bind(new BsonDocument { ["p"] = i });
                });
                foreach (var read in reads) read.Should().BeSameAs(reads[0]);
                reads[0].Clear();
                foreach (var binding in bindings) binding.Fields.Should().Equal("Age");
                sibling.Fields.Should().Equal("Age");
            }
        }

        /// <summary>
        /// The library must read the shared set. One internal read of the public property would copy the
        /// set again for every query, and a write would corrupt every expression that shares it.
        /// </summary>
        [Fact]
        public void Planning_and_running_queries_neither_copies_nor_changes_field_sets()
        {
            foreach (var indexes in new[] { QueryPlanCorpus.IndexSets[0], QueryPlanCorpus.IndexSets.Last() })
            {
                using var db = QueryPlanCorpus.Open(indexes);
                foreach (var entry in QueryPlanCorpus.Queries(indexes, exhaustive: false))
                {
                    var query = entry.Value();
                    var nodes = Roots(query).Where(x => x != null && !ReferenceEquals(x, BsonExpression.Root)).SelectMany(Nodes).ToArray();
                    var before = nodes.Select(x => string.Join(",", x.UsedFields)).ToArray();

                    try
                    {
                        using var reader = QueryPlanCorpus.Engine(db).Query(QueryPlanCorpus.Collection, query);
                        while (reader.Read()) { }
                    }
                    catch (Exception exception) when (exception is LiteException || exception is NotSupportedException || exception is InvalidCastException)
                    {
                        // some shapes are refused; they must leave the sets alone as well
                    }

                    nodes.Select(x => string.Join(",", x.UsedFields)).Should().Equal(before, entry.Key);
                    nodes.Where(x => CallerFields.GetValue(x) != null).Select(x => x.Source).Should().BeEmpty(entry.Key);
                }
            }
        }

        private static IEnumerable<BsonExpression> Roots(Query query) =>
            query.Where.Concat(query.Includes).Concat(query.OrderBy.Select(x => x.Expression))
                .Concat(new[] { query.Select, query.GroupBy, query.Having });

        private static IEnumerable<BsonExpression> Nodes(BsonExpression expression) => expression == null
            ? Enumerable.Empty<BsonExpression>()
            : new[] { expression }.Concat(Nodes(expression.Left)).Concat(Nodes(expression.Right));

        private static BsonExpression Create(string source) =>
            BsonExpression.Create(source, new BsonDocument { ["p"] = 1 });

        private sealed class Row
        {
            public int Id { get; set; }
            public int Age { get; set; }
            public string Name { get; set; }
        }
    }
}
