using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Expressions
{
    /// <summary>
    /// TryGetSingleIndexKey against GetIndexKeys for everything the expression language can call.
    /// </summary>
    public class SingleIndexKey_Tests
    {
        private static readonly string[] Arguments =
        {
            "$.Num", "$.Text", "$.Date", "$.List", "$.List[*]", "$.Sub", "$.Missing", "$.Missing[*]", "$.Items[*].Name", "2", "'a'", "$.Guid"
        };

        private static readonly BsonDocument[] Documents =
        {
            new BsonDocument { ["_id"] = 1 },
            new BsonDocument
            {
                ["_id"] = 2, ["Num"] = 3, ["Text"] = "abc", ["Date"] = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc),
                ["List"] = new BsonArray { 1, 1, 2 }, ["Sub"] = new BsonDocument { ["a"] = 1 }, ["Guid"] = Guid.Empty,
                ["Items"] = new BsonArray { new BsonDocument { ["Name"] = "x" }, new BsonDocument { ["Name"] = "x" } }
            },
            new BsonDocument { ["_id"] = 3, ["Num"] = "3", ["Text"] = 5, ["List"] = new BsonArray(), ["Sub"] = "x", ["Date"] = "2026-01-01" }
        };

        [Fact]
        public void Every_method_agrees_with_the_enumerable_path()
        {
            var random = new Random(3184);
            var skipped = new List<string>();
            foreach (var method in BsonExpression.Methods)
            {
                var count = method.GetParameters().Count(x => x.ParameterType != typeof(Collation));
                var compared = false;
                for (var trial = 0; trial < 40; trial++)
                {
                    var arguments = Enumerable.Range(0, count).Select(_ => Arguments[random.Next(Arguments.Length)]);
                    compared |= Compare($"{method.Name}({string.Join(", ", arguments)})");
                    if (count == 0) break;
                }
                if (!compared) skipped.Add(method.Name);
            }
            // Everything else is volatile (NOW, GUID, ...), which an index refuses.
            skipped.Should().Equal(BsonExpression.Methods
                .Where(x => x.GetCustomAttributes(typeof(VolatileAttribute), false).Length > 0).Select(x => x.Name));
        }

        [Fact]
        public void Every_function_path_and_operator_agrees_with_the_enumerable_path()
        {
            var operators = new[] { "+", "-", "*", "/", "%", "=", "!=", ">", ">=", "<", "<=", "LIKE", "AND", "OR" };
            var expressions = operators.SelectMany(op => Arguments.SelectMany(left => Arguments.Select(right => $"{left} {op} {right}")))
                .Concat(new[] { "=", ">", "<", "!=" }.SelectMany(op => new[] { "ANY", "ALL" }.Select(all => $"$.List[*] {all} {op} 1")))
                .Concat(Arguments)
                .Concat(new[]
                {
                    "$", "$.List[0]", "$.List[-1]", "$.List[@ > 1]", "($.List[*])", "($.Num)", "[$.Num, $.List[*]]", "{ a: $.List[*] }",
                    "MAP($.List[*] => @ + 1)", "MAP($.List => @)", "$.List[*] => @", "FILTER($.List[*] => @ > 1)", "SORT($.List[*] => @)",
                    "SORT($.List[*] => @, -1)", "COUNT(*)", "*", "FIRST(*)", "MAP(* => @.Num)", "VECTOR_SIM($.List, [1, 1, 2])",
                    "IIF($.Num = 3, $.List[*], $.Items[*])", "IIF(true, $.List[*], $.Num)"
                });
            var compared = expressions.Count(Compare);
            compared.Should().BeGreaterThan(900);
        }

        private static bool Compare(string text)
        {
            BsonExpression expression;
            try
            {
                expression = BsonExpression.Create(text);
            }
            catch (Exception ex) when (ex is LiteException || ex is ArgumentException)
            {
                return false; // the grammar refuses this combination, so no index can use it
            }
            if (expression.IsVolatile) return false;

            foreach (var collation in new[] { Collation.Binary, new Collation("en-US/IgnoreCase") })
            foreach (var document in Documents)
            {
                var expected = Outcome(() => expression.GetIndexKeys(document, collation).ToArray());
                var single = false;
                var actual = Outcome(() =>
                {
                    single = expression.IsScalar;
                    return expression.TryGetSingleIndexKey(document, collation, out var key) ? new[] { key } : null;
                });
                if (single) actual.Should().Be(expected, text);
                else actual.Should().Be("declined", text);
            }
            return true;
        }

        private static string Outcome(Func<BsonValue[]> keys)
        {
            try
            {
                var values = keys();
                return values == null ? "declined" : string.Join(";", values.Select(x => x is null ? "no value" : $"{x.Type}:{x}"));
            }
            catch (Exception ex)
            {
                return ex.GetType().Name + ": " + ex.Message;
            }
        }
    }
}
