using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace LiteDB.Tests.Expressions
{
    /// <summary>
    /// Random expression texts over every operator and value type, with literals, parameters, nested expressions
    /// and expressions that fail. The same seed always gives the same texts.
    /// </summary>
    internal sealed class ExpressionTextGenerator
    {
        internal static readonly string[] Comparisons = { "=", "!=", "<", "<=", ">", ">=", "LIKE", "IN", "BETWEEN" };

        internal static readonly string[] Literals =
        {
            "0", "1", "2", "-3", "2147483647", "2147483648", "-9000000000", "99999999999999999999", "0.0", "-0.0", "1.0", "1.5", "-2.25",
            "1e300", "0.1", "true", "false", "null", "\"\"", "\"a\"", "\"A\"", "\"abc\"", "\"a%\"", "\"%B_\"", "\"stra\u00dfe\"",
            "\"STRASSE\"", "\"\u00e9\"", "\"e\u0301\"", "\"i\"", "\"I\"", "'quo\\'te'",
            "{\"$guid\":\"0f8fad5b-d9cb-469f-a165-70867728950e\"}", "{\"$guid\":\"no guid\"}",
            "{\"$oid\":\"507f1f55bcf96cd799438110\"}", "{\"$oid\":\"no id\"}",
            "{\"$date\":\"2020-02-29T12:30:00.0000000Z\"}", "{\"$date\":\"no date\"}",
            "{\"$numberLong\":\"5\"}", "{\"$numberLong\":\"no number\"}", "{\"$numberDecimal\":\"1.50\"}", "{\"$numberDecimal\":\"x\"}",
            "{\"$binary\":\"AQID\"}", "{\"$binary\":\"not base 64\"}", "{\"$minValue\":\"1\"}", "{\"$maxValue\":\"1\"}", "{\"$minValue\":1}",
            "{}", "{x:1}", "{\"x y\":[1,{z:null}],x:\"a\"}", "{x:1,x:2}", "[]", "[1,2]", "[\"a\",null,1.5]", "[[1,2],[\"a\"]]",
            "[1,{\"$numberLong\":\"2\"},{x:[true]}]"
        };

        private static readonly string[] Scalars =
        {
            "$.i", "i", "$.s", "$.d", "$.b", "$.n", "$.missing", "$.doc", "$.doc.x", "$.arr", "$.arr[0]", "$.arr[-1]", "$.arr[@index]",
            "$.[\"odd name\"]", "$.t", "$.g", "$.m", "$", "$._id", "@", "@int", "@text", "@list", "@absent", "@doc"
        };

        // Never "$.x[*]" for a path that Scalars has as "$.x": "$.x ANY = 1" and "$.x[*] ANY = 1" have one Source but
        // treat a missing x differently, so the compiled-expression cache can give one the delegate of the other.
        private static readonly string[] Enumerables =
        {
            "$.items[*]", "$.items[@ > 1]", "$.items[@ != @int]", "$.docs[*].x", "$.docs[@.x = 2 OR @.x = 3].x", "$.tags[*]", "$.none[*]",
            "[1,2,\"a\"]", "MAP($.items[*] => @ + 1)", "FILTER($.tags[*] => @ LIKE \"a%\")", "$.arr", "$.i", "@list", "ITEMS([1,2])"
        };

        private readonly Random _random;

        internal ExpressionTextGenerator(int seed)
        {
            _random = new Random(seed);
        }

        internal string Next() => this.Boolean(_random.Next(4));

        internal BsonDocument Parameters() => new BsonDocument
        {
            ["int"] = _random.Next(-3, 4), ["index"] = _random.Next(-2, 4),
            ["text"] = this.Pick("a", "A", "abc", "%b%"), ["list"] = new BsonArray(1, "a", _random.Next(3)),
            ["doc"] = new BsonDocument { ["x"] = 1 }
        };

        internal static IEnumerable<BsonDocument> Documents()
        {
            yield return new BsonDocument();
            yield return new BsonDocument
            {
                ["_id"] = 1, ["i"] = 1, ["s"] = "abc", ["d"] = 1.5, ["b"] = true, ["n"] = BsonValue.Null, ["odd name"] = 2,
                ["doc"] = new BsonDocument { ["x"] = 1 }, ["arr"] = new BsonArray(1, 2, 3), ["items"] = new BsonArray(1, 2, 3), ["tags"] = new BsonArray("a", "A", "abc"),
                ["docs"] = new BsonArray(new BsonDocument { ["x"] = 1 }, new BsonDocument { ["x"] = 2 }),
                ["t"] = new DateTime(2020, 2, 29, 12, 30, 0, DateTimeKind.Utc), ["g"] = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"), ["m"] = 1.50m
            };
            yield return new BsonDocument
            {
                ["_id"] = "I", ["i"] = "I", ["s"] = "stra\u00dfe", ["d"] = -0.0, ["b"] = 0, ["n"] = "\u00e9", ["odd name"] = "a",
                ["doc"] = new BsonDocument { ["x"] = "a", ["y"] = BsonValue.Null }, ["arr"] = new BsonArray("a", BsonValue.Null, 5L), ["items"] = new BsonArray("a", BsonValue.Null, 5L), ["tags"] = new BsonArray(),
                ["docs"] = new BsonArray(1, new BsonDocument { ["x"] = 3 }), ["t"] = 5, ["g"] = ObjectId.Empty, ["m"] = BsonValue.MaxValue
            };
        }

        internal static IEnumerable<Collation> Collations()
        {
            var options = Enum.GetValues(typeof(CompareOptions)).Cast<CompareOptions>().Where(x => x != CompareOptions.StringSort).ToArray();
            var cultures = new[] { "", "en-US", "tr-TR", "de-DE", "ja-JP" };

            yield return null;

            foreach (var culture in cultures)
            {
                foreach (var option in options) yield return new Collation(culture + "/" + option);
            }
        }

        private string Boolean(int depth)
        {
            if (depth > 0 && _random.Next(3) > 0)
            {
                var left = this.Boolean(depth - 1);
                var right = this.Boolean(depth - 1);
                switch (_random.Next(5))
                {
                    case 0: case 1: return $"({left}) AND ({right})";
                    case 2: case 3: return $"({left}) OR ({right})";
                    default: return $"({left}) {this.Pick("=", "!=")} {(_random.Next(2) == 0 ? this.Pick("true", "false") : "(" + right + ")")}";
                }
            }

            switch (_random.Next(12))
            {
                case 0: return this.Value(2);
                case 1: return $"{this.Value(1)} = {this.Value(1)} {this.Pick("AND", "OR")} {this.Value(1)} > {this.Value(1)}";
                case 2: return $"IIF({this.Comparison()}, {this.Value(1)}, {this.Comparison()})";
                default: return this.Comparison();
            }
        }

        private string Comparison()
        {
            var operation = this.Pick(Comparisons);
            var quantifier = this.Pick("", "", "ANY ", "ALL ");
            var left = quantifier.Length == 0 || _random.Next(8) == 0 ? this.Value(1) : this.Pick(Enumerables);
            var right = operation == "BETWEEN" ? $"{this.Value(1)} AND {this.Value(1)}" :
                operation == "IN" && _random.Next(3) > 0 ? $"[{string.Join(",", Enumerable.Range(0, _random.Next(4)).Select(_ => this.Value(1)))}]" :
                _random.Next(30) == 0 ? "$.items[*]" : this.Value(1);

            return $"{left} {quantifier}{operation} {right}";
        }

        private string Value(int depth)
        {
            switch (_random.Next(depth > 0 ? 9 : 7))
            {
                case 0: case 1: case 2: return this.Pick(Literals);
                case 3: return _random.Next(-5, 5).ToString(CultureInfo.InvariantCulture);
                case 4: case 5: case 6: return this.Pick(Scalars);
                case 7: return $"({this.Value(depth - 1)} {this.Pick("+", "-", "*", "/", "%")} {this.Value(depth - 1)})";
                default: return this.Pick("LENGTH({0})", "UPPER({0})", "SUBSTRING(\"ab\", {0})", "ARRAY({0})", "[{0},1]", "{{k:{0}}}", "INT32({0})", "COALESCE({0},1)")
                    .Replace("{0}", this.Value(depth - 1)).Replace("{{", "{").Replace("}}", "}");
            }
        }

        private string Pick(params string[] values) => values[_random.Next(values.Length)];
    }
}
