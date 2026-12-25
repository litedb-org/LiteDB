using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using static LiteDB.BsonExpressionFactory;

namespace LiteDB
{
    internal sealed partial class LinqExpressionTranslator
    {
        private BsonExpression TranslateComplement(UnaryExpression node)
        {
            // the complement is rewritten as -1 - x, which only holds when the result is a
            // signed type wide enough to keep it: an unsigned result wraps instead
            if (!IsComplementSupported(node.Type))
                throw Unsupported(node, $"~{TypeName(node.Type)} (supported for signed integers; cast the value or filter in memory)");

            var operand = node.Operand;
            var conversions = new List<Type>();

            while (operand is UnaryExpression conversion &&
                (conversion.NodeType == ExpressionType.Convert || conversion.NodeType == ExpressionType.ConvertChecked))
            {
                conversions.Add(conversion.Type);
                operand = conversion.Operand;
            }

            if (operand.Type.GetTypeInfo().IsEnum || operand.Type == typeof(char))
                throw Unsupported(node, $"~{TypeName(operand.Type)} (supported for signed integers; cast the value or filter in memory)");

            // translating the operand drops its conversions, which only preserves the original
            // semantics while every one of them can still represent the value being complemented
            foreach (var target in conversions)
            {
                if (!LinqNumericConversions.IsWidening(operand.Type, target))
                    throw Unsupported(node, $"~({target.Name}){operand.Type.Name} (the cast cannot be applied before the complement; filter in memory)");
            }

            return Subtract(node.Operand.Type == typeof(long) ? new BsonValue(-1L) : new BsonValue(-1), node.Operand);
        }

        private static bool IsComplementSupported(Type type) =>
            !type.GetTypeInfo().IsEnum &&
            (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(sbyte));

        private static bool IsNegateSupported(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;

            return !type.GetTypeInfo().IsEnum &&
                (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(sbyte) ||
                 type == typeof(byte) || type == typeof(ushort) || type == typeof(uint) ||
                 type == typeof(double) || type == typeof(float) || type == typeof(decimal));
        }

        private static string TypeName(Type type)
        {
            var underlying = Nullable.GetUnderlyingType(type);
            return underlying == null ? type.Name : underlying.Name + "?";
        }

        // the left operand is bound as a parameter: an inline Int64 constant would render to the
        // same source as an Int32 one, and expressions are compiled and cached by source
        private BsonExpression Subtract(BsonValue left, Expression right) =>
            Group(Binary("-", Bind(left), Translate(right), _context, _parameters));

        private static BsonValue Zero(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;

            return type == typeof(double) || type == typeof(float) ? new BsonValue(0d) :
                type == typeof(long) || type == typeof(ulong) ? new BsonValue(0L) :
                new BsonValue(0);
        }
    }
}
