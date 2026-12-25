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
    /// </summary>
    public class ExpressionClrNull_Tests
    {
        private static readonly BsonValue[] _values =
        {
            BsonValue.Null, BsonValue.MinValue, BsonValue.MaxValue, 0, 1, 2L, 1.5, 2.5m, true, false, "", "a", "year", "en-US",
            "x1", "[1,null]", "OrdinalIgnoreCase", "<", new DateTime(2024, 2, 29), Guid.Empty, new ObjectId("5f1e1f1e1f1e1f1e1f1e1f1e"),
            new byte[] { 1, 2 }, new BsonArray(), new BsonArray { BsonValue.Null, 1 }, new BsonDocument(),
            new BsonDocument { ["a"] = BsonValue.Null, ["b"] = 1 }, new BsonVector(new[] { 1f, 2f })
        };

        private static readonly BsonValue[] _fewValues =
        {
            BsonValue.Null, 0, "a", "Ordinal", true, new BsonArray { BsonValue.Null }, new BsonDocument()
        };

        private static readonly IEnumerable<BsonValue>[] _sequences =
        {
            new BsonValue[0], new BsonValue[] { BsonValue.Null }, new BsonValue[] { 1, BsonValue.Null, "a" }, _values
        };

        // IIF is compiled to a conditional expression and has no body of its own.
        private static readonly Dictionary<string, MethodInfo> _methods =
            typeof(BsonExpressionMethods).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(x => x.Name != "IIF")
                .Concat(typeof(BsonExpressionOperators).GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Where(x => x.GetParameters().All(p => IsSupported(p.ParameterType))))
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
                catch (TargetInvocationException)
                {
                    // Refusing an argument with an exception is fine.
                }
                catch (Exception error) when (!(error is InvalidOperationException && error.Message.EndsWith("a CLR null")))
                {
                    // A lazy sequence refuses its arguments while it is read.
                }
            }

            returned.Should().BePositive("the function must have been reached with accepted arguments");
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
                : type == typeof(BsonValue) ? (parameters.Length > 3 ? _fewValues : _values)
                : (object[])_sequences;

            foreach (var candidate in candidates)
            {
                arguments[position] = candidate;
                foreach (var combination in Combine(parameters, position + 1, arguments)) yield return combination;
            }
        }

        private static string Show(object argument) =>
            argument is BsonValue value ? $"{value.Type} {value.ToString()}" : argument is Collation ? "collation" : "sequence";
    }
}
