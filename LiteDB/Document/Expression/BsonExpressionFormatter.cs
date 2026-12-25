using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace LiteDB
{
    // Formatting is an output of construction, never an input to LINQ translation.
    internal static class BsonExpressionFormatter
    {
        internal static string Key(string name) => name.IsWord() ? name : JsonSerializer.Serialize(name);

        internal static string PathField(string name) => name.IsWord() ? name : "[" + JsonSerializer.Serialize(name) + "]";

        internal static string Constant(BsonValue value) => value.IsDouble ?
            Double(value.AsDouble) :
            value.IsInt64 ? value.AsInt64.ToString(CultureInfo.InvariantCulture) : JsonSerializer.Serialize(value);

        // The text is also the compiled-expression cache key, so distinct doubles need distinct
        // text: keep the short fixed form only when it parses back to the same bits.
        private static string Double(double value)
        {
            var text = value.ToString("0.0########", CultureInfo.InvariantCulture);
            if (double.IsNaN(value) || double.IsInfinity(value)) return text;

            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                BitConverter.DoubleToInt64Bits(parsed) == BitConverter.DoubleToInt64Bits(value)
                ? text
                : JsonSerializer.Serialize(value);
        }

        // Each composite text comes in two forms: Source, and with exact the ExactSource.
        private static string Text(BsonExpression expression, bool exact) => exact ? expression.ExactSource : expression.Source;

        private static string Operand(BsonExpression expression, bool exact) => exact ? expression.OperandText : expression.Source;

        internal static string Call(string name, IEnumerable<BsonExpression> arguments, bool exact = false) =>
            name.ToUpperInvariant() + "(" + string.Join(",", arguments.Select(x => Text(x, exact))) + ")";

        internal static string Binary(string operation, BsonExpression left, BsonExpression right) =>
            left.Source + operation + right.Source;

        internal static string ExactBinary(string operation, string left, string right) =>
            left + operation + (StartsComment(operation, right) ? " " : "") + right;

        // `a - -1` without the space is `a` and a comment.
        internal static bool StartsComment(string operation, string right) =>
            operation == "-" && right.StartsWith("-", StringComparison.Ordinal);

        internal static string Array(IEnumerable<BsonExpression> values, bool exact = false) =>
            "[" + string.Join(",", values.Select(x => Text(x, exact))) + "]";

        internal static string Document(KeyValuePair<string, BsonExpression>[] fields, BsonExpression[] values, bool exact = false) =>
            "{" + string.Join(",", fields.Select((x, i) => Key(x.Key) + ":" + Text(values[i], exact))) + "}";

        internal static string Function(string name, BsonExpression left, BsonExpression right, IEnumerable<BsonExpression> arguments,
            bool exact = false) =>
            name + "(" + Operand(left, exact) + (right == null ? "" : "=>" + Text(right, exact)) +
            string.Concat(arguments.Select(x => "," + Text(x, exact))) + ")";
    }
}
