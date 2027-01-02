using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Expressions
{
    /// <summary>
    /// The engine reads the type of every expression result, so no function or operator may return a CLR
    /// null, neither as its result nor inside a returned sequence. "No value" is BsonValue.Null (#3191).
    /// The sweep calls each one not listed as excluded with combinations of sample values; it does not prove every branch.
    /// </summary>
    public class ExpressionClrNull_Tests
    {
        private static readonly BsonValue[] _values =
        {
            BsonValue.Null, BsonValue.MinValue, BsonValue.MaxValue, 0, 1, 2L, 1.5, 2.5m, true, false, "", "a", "year", "en-US",
            "x1", "[1,null]", "OrdinalIgnoreCase", "<", new DateTime(2024, 2, 29), Guid.Empty, new ObjectId("5f1e1f1e1f1e1f1e1f1e1f1e"),
            new byte[] { 1, 2 }, new BsonArray(), new BsonArray { BsonValue.Null, 1 },
            new BsonArray { 1, "a" }, new BsonArray { 0, 0 }, new BsonDocument(),
            new BsonDocument { ["a"] = BsonValue.Null, ["b"] = 1 }, new BsonVector(new[] { 1f, 2f })
        };

        private static readonly BsonValue[] _fewValues =
        {
            BsonValue.Null, 0, "a", "Ordinal", true, new BsonArray { BsonValue.Null }, new BsonDocument()
        };

        // Text the conversions accept; only for functions of one or two parameters, to bound the combinations.
        private static readonly BsonValue[] _parsedValues = _values.Concat(new BsonValue[]
        {
            "12", "2024-02-29", "3f2504e0-4f89-11d3-9a0c-0305e82c3301", "5f1e1f1e1f1e1f1e1f1e1f1e", "AQI=", "true"
        }).ToArray();

        // Parameters that select a branch by name.
        private static readonly Dictionary<string, BsonValue[]> _selectors = new Dictionary<string, BsonValue[]>
        {
            ["operation"] = new BsonValue[] { "<", "<=", ">", ">=", "=", "!=" },
            ["liftToNull"] = new BsonValue[] { true, false },
            ["dateInterval"] = new BsonValue[] { BsonValue.Null, "year", "M", "day", "hour", "minute", "second", "other" }
        };

        // These need an expression, a name or a CLR array, so expression rows below cover them.
        // IIF is compiled to a conditional expression and has no body of its own.
        private static readonly string[] _excluded =
        {
            "BsonExpressionMethods.IIF",
            "BsonExpressionMethods.NOT_CAPTURED", // only reports an error
            "BsonExpressionOperators.PARAMETER_PATH", "BsonExpressionOperators.MEMBER_PATH",
            "BsonExpressionOperators.ARRAY_INDEX", "BsonExpressionOperators.ARRAY_FILTER",
            "BsonExpressionOperators.DOCUMENT_INIT", "BsonExpressionOperators.ARRAY_INIT",
            "BsonExpressionFunctions.MAP", "BsonExpressionFunctions.FILTER",
            "BsonExpressionFunctions.SORT", "BsonExpressionFunctions.VECTOR_SIM"
        };

        private static readonly IEnumerable<BsonValue>[] _sequences =
        {
            new BsonValue[0], new BsonValue[] { BsonValue.Null }, new BsonValue[] { 1, BsonValue.Null, "a" }, _values
        };

        private static readonly Dictionary<string, MethodInfo> _methods =
            new[] { typeof(BsonExpressionMethods), typeof(BsonExpressionOperators), typeof(BsonExpressionFunctions) }
                .SelectMany(x => x.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .Where(x => !_excluded.Contains(x.DeclaringType.Name + "." + x.Name))
                .ToDictionary(x => $"{x.DeclaringType.Name}.{x.Name}({string.Join(",", x.GetParameters().Select(p => p.Name))})");

        public static IEnumerable<object[]> Methods() => _methods.Keys.Select(x => new object[] { x });

        [Theory]
        [MemberData(nameof(Methods))]
        public void Result_is_never_a_clr_null(string name)
        {
            var method = _methods[name];
            var returned = 0;

            foreach (var arguments in Combine(method.GetParameters(), 0, new object[method.GetParameters().Length]))
            {
                try
                {
                    var result = method.Invoke(null, arguments);
                    var values = result is BsonValue || result == null ? new[] { (BsonValue)result } : (IEnumerable<BsonValue>)result;
                    foreach (var value in values)
                    {
                        if (ReferenceEquals(value, null))
                            throw new InvalidOperationException($"{name}({string.Join(", ", arguments.Select(Show))}) returned a CLR null");
                    }
                    returned++;
                }
                catch (TargetInvocationException error) when (!(error.InnerException is NullReferenceException))
                {
                    // Refusing an argument with an exception is fine, but not by running into a CLR null.
                }
                catch (Exception error) when (!(error is TargetInvocationException || error is NullReferenceException ||
                    error is InvalidOperationException && error.Message.EndsWith("a CLR null")))
                {
                    // A lazy sequence refuses its arguments while it is read.
                }
            }

            returned.Should().BePositive("the function must have been reached with accepted arguments");
        }

        [Fact]
        public void Parameter_gives_bson_null_only_if_that_is_its_value()
        {
            var document = new BsonDocument();

            Assert.Same(BsonValue.Null, BsonExpression.Create("@value", new BsonDocument { ["value"] = BsonValue.Null }).ExecuteScalar(document));
            Assert.Same(BsonValue.Null, BsonExpression.Create("@0", new BsonValue[] { null }).ExecuteScalar(document));
            Assert.Throws<LiteException>(() => BsonExpression.Create("@missing").ExecuteScalar(document));
        }

        [Theory]
        [InlineData("FIRST([])")]
        [InlineData("LAST([])")]
        [InlineData("FIRST($.Tags[*])")]
        [InlineData("LAST($.Tags[*])")]
        [InlineData("FIRST($.Tags[@ > 5])")]
        [InlineData("LAST(FILTER($.Tags => @ > 5))")]
        [InlineData("MATCH($._id, 'a', 0)")]
        [InlineData("MATCH('a', 1, 0)")]
        [InlineData("COALESCE(FIRST($.Tags[*]), null)")]
        [InlineData("UPPER(LAST($.Tags[*]))")]
        [InlineData("FIRST($.Tags[*]) + 1")]
        [InlineData("FIRST(MAP([1] => MATCH(@, 'a', 0)))")]
        public void Expression_without_a_value_gives_bson_null(string source)
        {
            var document = new BsonDocument { ["_id"] = 1, ["Tags"] = new BsonArray() };
            var expression = BsonExpression.Create(source);

            Assert.Same(BsonValue.Null, expression.ExecuteScalar(document));
            Assert.Same(BsonValue.Null, expression.Execute(document).Single());
            BsonExpression.Create($"{source} = null").ExecuteScalar(document).AsBoolean.Should().BeTrue();
        }

        [Theory]
        [InlineData("$.Missing")]
        [InlineData("$.Tags.x")]
        [InlineData("$._id.x.y")]
        [InlineData("$.Tags[0]")]
        [InlineData("$.Tags[-1]")]
        [InlineData("$._id[0]")]
        [InlineData("$.Nulls[0]")]
        [InlineData("$.Nulls[*]")]
        [InlineData("$.Nulls[@ = null]")]
        [InlineData("MAP($.Nulls => @)")]
        [InlineData("MAP([1] => @.x)")]
        [InlineData("FILTER($.Nulls => @ = null)")]
        [InlineData("SORT($.Nulls => @)")]
        [InlineData("SORT($.Nulls => @, 'desc')")]
        [InlineData("VECTOR_SIM($.Missing, [1])")]
        [InlineData("VALUES({ a: $.Missing })")]
        [InlineData("ITEMS([$.Missing])")]
        [InlineData("IIF(true, $.Missing, 1)")]
        public void Expression_with_null_input_gives_bson_null(string source)
        {
            var document = new BsonDocument
            {
                ["_id"] = 1, ["Tags"] = new BsonArray(), ["Nulls"] = new BsonArray { BsonValue.Null }
            };

            Assert.Same(BsonValue.Null, BsonExpression.Create(source).Execute(document).Single());
        }

        [Theory]
        [InlineData("$")]
        [InlineData("@")]
        [InlineData("$._id")]
        [InlineData("$.Ones[0]")]
        [InlineData("$.Ones[*]")]
        [InlineData("$.Ones[@ = 1]")]
        [InlineData("MAP($.Ones => @)")]
        [InlineData("MAP([1] => ITEMS($.Ones))")]
        [InlineData("[$.Missing]")]
        [InlineData("{ a: $.Missing }")]
        [InlineData("{ '$binary': 'AQI=' }")]
        [InlineData("{ '$oid': '5f1e1f1e1f1e1f1e1f1e1f1e' }")]
        [InlineData("{ '$guid': '3f2504e0-4f89-11d3-9a0c-0305e82c3301' }")]
        [InlineData("{ '$date': '2024-02-29' }")]
        [InlineData("{ '$numberLong': '12' }")]
        [InlineData("{ '$numberDecimal': '12' }")]
        [InlineData("{ '$minValue': '1' }")]
        [InlineData("{ '$maxValue': '1' }")]
        public void Expression_with_a_value_gives_it(string source)
        {
            var document = new BsonDocument { ["_id"] = 1, ["Ones"] = new BsonArray { 1 } };
            var value = BsonExpression.Create(source).Execute(document).Single();

            Assert.NotNull((object)value);
            value.IsNull.Should().BeFalse();
        }

        [Fact]
        public void Supplied_parameters_give_their_value()
        {
            var parameters = new BsonDocument { ["one"] = 1, ["none"] = null };

            BsonExpression.Create("@one", parameters).ExecuteScalar(new BsonDocument()).AsInt32.Should().Be(1);
            Assert.Same(BsonValue.Null, BsonExpression.Create("@none", parameters).ExecuteScalar(new BsonDocument()));
        }

        private static bool IsSupported(Type type) =>
            type == typeof(BsonValue) || type == typeof(IEnumerable<BsonValue>) || type == typeof(Collation);

        private static IEnumerable<object[]> Combine(ParameterInfo[] parameters, int position, object[] arguments)
        {
            if (position == parameters.Length)
            {
                yield return arguments.ToArray();
                yield break;
            }

            var type = parameters[position].ParameterType;
            IsSupported(type).Should().BeTrue("the test must know how to call {0}", type);
            var candidates = type == typeof(Collation) ? new object[] { Collation.Binary }
                : type == typeof(BsonValue) ? Values(parameters, parameters[position].Name)
                : (object[])_sequences;

            foreach (var candidate in candidates)
            {
                arguments[position] = candidate;
                foreach (var combination in Combine(parameters, position + 1, arguments)) yield return combination;
            }
        }

        private static BsonValue[] Values(ParameterInfo[] parameters, string name) =>
            _selectors.TryGetValue(name, out var selected) ? selected
                : parameters.Length > 3 ? _fewValues
                : parameters.Length > 2 ? _values : _parsedValues;

        private static string Show(object argument) =>
            argument is BsonValue value ? $"{value.Type} {value.ToString()}" : argument is Collation ? "collation" : "sequence";
    }
}
