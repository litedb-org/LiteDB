using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace LiteDB
{
    public partial class Query
    {
        /// <summary>
        /// Writes the values into the expression. Vectors have no literal: their text would be read as an array and
        /// select other documents, so they are passed as parameters.
        /// </summary>
        internal static BsonExpression CreateLiteralQuery(string field, string operation, params BsonValue[] values)
        {
            if (values.Any(ContainsVector)) return CreateValueQuery(field, operation, values);

            var literals = values.Select(x => (object)(x ?? BsonValue.Null).ToString()).ToArray();

            return BsonExpression.Create(field + " " + string.Format(CultureInfo.InvariantCulture, operation, literals));
        }

        private static bool ContainsVector(BsonValue value)
        {
            if (value == null) return false;
            if (!value.IsArray && !value.IsDocument) return value.IsVector;

            var lowStack = NestingGuard.Enter();
            try
            {
                return value.IsArray ? value.AsArray.Any(ContainsVector) : value.AsDocument.Values.Any(ContainsVector);
            }
            finally
            {
                if (lowStack) NestingGuard.Exit();
            }
        }

        internal static BsonExpression CreateValueQuery(string field, string operation, params BsonValue[] values)
        {
            // Field accepts an expression, so do not capture its existing unbound
            // parameter names when supplying the helper's comparison values.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tokenizer = new Tokenizer(field);
            Token token;
            while ((token = tokenizer.ReadToken(false)).Type != TokenType.EOF)
            {
                if (token.Type != TokenType.At) continue;
                var next = tokenizer.LookAhead(false);
                if (next.Type == TokenType.Word || next.Type == TokenType.Int)
                    names.Add(tokenizer.ReadToken(false).Value);
            }
            var parameters = new BsonDocument();
            var placeholders = new object[values.Length];
            var index = 0;
            for (var i = 0; i < values.Length; i++)
            {
                string name;
                do { name = "__queryValue" + index++; } while (!names.Add(name));
                placeholders[i] = "@" + name;
                parameters[name] = SnapshotQueryValue(values[i]);
            }
            return BsonExpression.Create(field + " " + string.Format(CultureInfo.InvariantCulture, operation, placeholders), parameters);
        }

        private static BsonValue SnapshotQueryValue(BsonValue value)
        {
            if (value == null) return BsonValue.Null;
            if (value.IsArray || value.IsDocument)
            {
                var lowStack = NestingGuard.Enter();
                try
                {
                    if (value.IsArray) return new BsonArray(value.AsArray.Select(SnapshotQueryValue));
                    var copy = new BsonDocument();
                    foreach (var item in value.AsDocument) copy[item.Key] = SnapshotQueryValue(item.Value);
                    return copy;
                }
                finally
                {
                    if (lowStack) NestingGuard.Exit();
                }
            }
            if (value.IsBinary) return new BsonValue((byte[])value.AsBinary.Clone());
            if (value.Type == BsonType.Vector) return new BsonVector((float[])value.AsVector.Clone());
            return value;
        }
    }
}
