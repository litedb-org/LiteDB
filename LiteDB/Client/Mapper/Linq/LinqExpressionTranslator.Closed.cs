using System;
using System.Linq.Expressions;
using System.Reflection;
using static LiteDB.BsonExpressionFactory;

namespace LiteDB
{
    // Parts of a query that need no document are computed by the CLR while the query is translated. The CLR itself would
    // compute them only for a document that reaches them: `to == null || x.At.Date <= to.Value.Date`.
    internal sealed partial class LinqExpressionTranslator
    {
        /// <summary>
        /// Stands for the value of a part that cannot be computed. The query fails when a document needs it.
        /// </summary>
        private sealed class FailedCapture
        {
            internal string Reason { get; }

            internal FailedCapture(Expression node, Exception exception)
            {
                while (exception is TargetInvocationException && exception.InnerException != null) exception = exception.InnerException;

                Reason = $"`{node}`: {exception.GetType().Name}: {exception.Message}";
            }
        }

        private static object Capture(Expression node)
        {
            try
            {
                return Evaluate(node);
            }
            catch (Exception exception)
            {
                return new FailedCapture(node, exception);
            }
        }

        private BsonExpression BindCaptured(Expression node) => Bind(Capture(node), node);

        /// <summary>
        /// Whether a value is read from a captured object with members only: <c>filter == null || x.Id == filter.Id</c>.
        /// A call of the application's own code that fails still ends the translation.
        /// </summary>
        private static bool IsMemberOfCaptured(MemberExpression node)
        {
            Expression target = node;

            while (target is MemberExpression member) target = member.Expression;

            return target == null || target is ConstantExpression;
        }

        private BsonExpression Fail(FailedCapture failed)
        {
            // the next call may have a value, so this translation is not kept
            Bindings?.Add(null);
            _isRefusable = true;

            var name = "p" + _parameterIndex++;
            _parameters[name] = failed.Reason;
            return Call("NOT_CAPTURED", new[] { Parameter(name, _context, _parameters) }, _context, _parameters);
        }

        /// <summary>
        /// The captured side of a comparison with an enum that is stored by name, as a value of that enum.
        /// </summary>
        private static Expression EnumConstant(Type type, Expression node)
        {
            var value = Capture(node);

            return value == null || value is FailedCapture ? Expression.Constant(value) : Expression.Constant(Enum.ToObject(type, value), type);
        }

        /// <summary>
        /// Whether a cast of a captured number can give another number. The engine rounds where the CLR cuts, and drops
        /// the other casts.
        /// </summary>
        private static bool IsCapturedCast(UnaryExpression node)
        {
            if (node.NodeType != ExpressionType.Convert && node.NodeType != ExpressionType.ConvertChecked) return false;

            var from = Underlying(node.Operand.Type);
            var to = Underlying(node.Type);

            return IsNumber(from) && IsNumber(to) && !LinqNumericConversions.IsLossless(from, to) &&
                !ParameterExpressionVisitor.Test(node) && !ContainsServerRuntime(node);
        }
    }
}
