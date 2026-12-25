using System.Collections.Generic;
using static LiteDB.BsonExpressionFactory;

namespace LiteDB
{
    internal partial class BsonExpressionParser
    {
        /// <summary>
        /// Start parse string into linq expression. Read path, function or base type bson values (int, double, bool, string)
        /// </summary>
        public static BsonExpression ParseSingleExpression(Tokenizer tokenizer, ExpressionContext context, BsonDocument parameters, DocumentScope scope)
        {
            // arrays, documents, parentheses and arguments come back here
            var lowStack = NestingGuard.Enter();
            try
            {
                return ParseSinglePart(tokenizer, context, parameters, scope);
            }
            finally
            {
                if (lowStack) NestingGuard.Exit();
            }
        }

        private static BsonExpression ParseSinglePart(Tokenizer tokenizer, ExpressionContext context, BsonDocument parameters, DocumentScope scope)
        {
            // read next token and test with all expression parts
            var token = tokenizer.ReadToken();

            return
                TryParseDouble(tokenizer, parameters) ??
                TryParseInt(tokenizer, parameters) ??
                TryParseBool(tokenizer, parameters) ??
                TryParseNull(tokenizer, parameters) ??
                TryParseString(tokenizer, parameters) ??
                TryParseSource(tokenizer, context, parameters, scope) ??
                TryParseDocument(tokenizer, context, parameters, scope) ??
                TryParseArray(tokenizer, context, parameters, scope) ??
                TryParseParameter(tokenizer, context, parameters, scope) ??
                TryParseInnerExpression(tokenizer, context, parameters, scope) ??
                TryParseFunction(tokenizer, context, parameters, scope) ??
                TryParseMethodCall(tokenizer, context, parameters, scope) ??
                TryParsePath(tokenizer, context, parameters, scope) ??
                throw LiteException.UnexpectedToken(token);
        }

        private static BsonExpression ParseFunction(string functionName, BsonExpressionType type,
            Tokenizer tokenizer, ExpressionContext context, BsonDocument parameters, DocumentScope scope,
            bool convertScalarLeftToEnumerable = true, bool isScalarResult = false)
        {
            if (tokenizer.LookAhead().Type != TokenType.OpenParenthesis) return null;
            tokenizer.ReadToken().Expect(TokenType.OpenParenthesis);
            var left = ParseSingleExpression(tokenizer, context, parameters, scope);
            BsonExpression right = null;
            var arguments = new List<BsonExpression>();
            if (tokenizer.LookAhead().Type == TokenType.Equals)
            {
                tokenizer.ReadToken().Expect(TokenType.Equals);
                tokenizer.ReadToken().Expect(TokenType.Greater);
                right = BsonExpression.ParseAndCompile(tokenizer, BsonExpressionParserMode.Full, parameters,
                    left.Type == BsonExpressionType.Source ? DocumentScope.Source : DocumentScope.Current);
            }
            if (tokenizer.LookAhead().Type != TokenType.CloseParenthesis)
            {
                tokenizer.ReadToken().Expect(TokenType.Comma);
                while (!tokenizer.CheckEOF())
                {
                    arguments.Add(ParseFullExpression(tokenizer, context, parameters, scope));
                    if (tokenizer.LookAhead().Type != TokenType.Comma) break;
                    tokenizer.ReadToken();
                }
            }
            tokenizer.ReadToken().Expect(TokenType.CloseParenthesis);
            return Function(functionName, type, left, right, arguments, context, parameters,
                convertScalarLeftToEnumerable, isScalarResult);
        }
    }
}
