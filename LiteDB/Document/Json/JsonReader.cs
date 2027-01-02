using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using static LiteDB.Constants;

namespace LiteDB
{
    /// <summary>
    /// A class that read a json string using a tokenizer (without regex)
    /// </summary>
    public class JsonReader
    {
        private readonly static IFormatProvider _numberFormat = CultureInfo.InvariantCulture.NumberFormat;

        private readonly Tokenizer _tokenizer = null;

        public long Position { get { return _tokenizer.Position; } }

        public JsonReader(TextReader reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));

            _tokenizer = new Tokenizer(reader) { StrictStrings = true };
        }

        internal JsonReader(Tokenizer tokenizer)
        {
            _tokenizer = tokenizer ?? throw new ArgumentNullException(nameof(tokenizer));
        }

        /// <summary>
        /// Read the next value, or null at the end of the input. What follows the value stays unread, so
        /// repeated calls read several documents from one reader.
        /// </summary>
        public BsonValue Deserialize()
        {
            var token = _tokenizer.ReadToken();

            if (token.Type == TokenType.EOF) return BsonValue.Null;

            var value = this.ReadValue(token);

            return value;
        }

        /// <summary>
        /// Refuse anything but whitespace and comments after the value that was read.
        /// </summary>
        internal void ExpectEnd() => _tokenizer.ReadToken().Expect(TokenType.EOF);

        public IEnumerable<BsonValue> DeserializeArray()
        {
            var token = _tokenizer.ReadToken();

            if (token.Type == TokenType.EOF) yield break;

            token.Expect(TokenType.OpenBracket);

            token = _tokenizer.ReadToken();

            while (token.Type != TokenType.CloseBracket)
            {
                yield return this.ReadValue(token);

                token = _tokenizer.ReadToken();

                if (token.Type == TokenType.Comma)
                {
                    token = _tokenizer.ReadToken();
                }
            }

            token.Expect(TokenType.CloseBracket);

            yield break;
        }

        internal BsonValue ReadValue(Token token)
        {
            var value = token.Value;
            switch (token.Type)
            {
                case TokenType.String: return value;
                case TokenType.OpenBrace:
                case TokenType.OpenBracket: return this.ReadContainer(token.Type == TokenType.OpenBracket);
                case TokenType.Minus:
                    // read next token (must be a number)
                    var number = _tokenizer.ReadToken(false).Expect(TokenType.Int, TokenType.Double);
                    value = '-' + number.Value;
                    if (number.Type == TokenType.Int)
                        goto case TokenType.Int;
                    else if (number.Type == TokenType.Double)
                        goto case TokenType.Double;
                    else
                        break;
                case TokenType.Int:
                    return ParseInteger(value);
                case TokenType.Double:
                    var parsed = Convert.ToDouble(value, _numberFormat);
                    // Older runtimes normalize parsed negative zero to positive zero.
                    return new BsonValue(parsed == 0 && value[0] == '-'
                        ? BitConverter.Int64BitsToDouble(long.MinValue)
                        : parsed);
                case TokenType.Word:
                    switch (value.ToLower())
                    {
                        case "null": return BsonValue.Null;
                        case "true": return true;
                        case "false": return false;
                        default: throw LiteException.UnexpectedToken(token);
                    }
            }

            throw LiteException.UnexpectedToken(token);
        }

        /// <summary>
        /// Read an integer lexeme into the narrowest numeric type that holds it. Beyond Int64 the value stays a
        /// number (exact as Decimal, approximate as Double) so arithmetic and ordering never turn into string operations.
        /// </summary>
        internal static BsonValue ParseInteger(string value)
        {
            if (Int32.TryParse(value, NumberStyles.Any, _numberFormat, out var i32)) return new BsonValue(i32);
            if (Int64.TryParse(value, NumberStyles.Any, _numberFormat, out var i64)) return new BsonValue(i64);
            if (Decimal.TryParse(value, NumberStyles.Any, _numberFormat, out var dec)) return new BsonValue(dec);

            // Runtimes disagree on whether an unrepresentable Double parses to infinity or throws.
            if (!Double.TryParse(value, NumberStyles.Any, _numberFormat, out var dbl) || Double.IsInfinity(dbl))
            {
                throw new OverflowException($"Integer literal `{value}` is too large for a Double.");
            }

            return new BsonValue(dbl);
        }

        private BsonValue ReadContainer(bool array)
        {
            var lowStack = NestingGuard.Enter();
            try
            {
                return array ? this.ReadArray() : this.ReadObject();
            }
            finally
            {
                if (lowStack) NestingGuard.Exit();
            }
        }

        private BsonValue ReadObject()
        {
            var obj = new BsonDocument();

            var token = _tokenizer.ReadToken(); // read "<key>"

            while (token.Type != TokenType.CloseBrace)
            {
                token.Expect(TokenType.String, TokenType.Word);

                var key = token.Value;

                token = _tokenizer.ReadToken(); // read ":"

                token.Expect(TokenType.Colon);

                token = _tokenizer.ReadToken(); // read "<value>"

                // check if not a special data type - only if is first attribute
                if (key[0] == '$' && obj.Count == 0)
                {
                    var val = this.ReadExtendedDataType(key, token.Value);

                    // if val is null then it's not a extended data type - it's just a object with $ attribute
                    if (!val.IsNull) return val;
                }

                obj[key] = this.ReadValue(token); // read "," or "}"

                token = _tokenizer.ReadToken();

                if (token.Type == TokenType.Comma)
                {
                    token = _tokenizer.ReadToken(); // read "<key>"
                }
            }

            return obj;
        }

        private BsonArray ReadArray()
        {
            var arr = new BsonArray();

            var token = _tokenizer.ReadToken();

            while (token.Type != TokenType.CloseBracket)
            {
                var value = this.ReadValue(token);

                arr.Add(value);

                token = _tokenizer.ReadToken();

                if (token.Type == TokenType.Comma)
                {
                    token = _tokenizer.ReadToken();
                }
            }

            return arr;
        }

        private BsonValue ReadExtendedDataType(string key, string value)
        {
            BsonValue val;

            switch (key)
            {
                case "$binary": val = new BsonValue(Convert.FromBase64String(value)); break;
                case "$oid": val = new BsonValue(new ObjectId(value)); break;
                case "$guid": val = new BsonValue(new Guid(value)); break;
                case "$date": val = DateText.TryParse(value, null, true, out var date) ? date : DateTime.Parse(value); break; // Parse throws the error
                case "$numberLong": val = new BsonValue(Convert.ToInt64(value, _numberFormat)); break;
                case "$numberDecimal": val = new BsonValue(Convert.ToDecimal(value, _numberFormat)); break;
                case "$minValue": val = BsonValue.MinValue; break;
                case "$maxValue": val = BsonValue.MaxValue; break;

                default: return BsonValue.Null; // is not a special data type
            }

            _tokenizer.ReadToken().Expect(TokenType.CloseBrace);

            return val;
        }
    }
}
