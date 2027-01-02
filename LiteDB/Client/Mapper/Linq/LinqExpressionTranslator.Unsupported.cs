using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using static LiteDB.BsonExpressionFactory;

namespace LiteDB
{
    // The engine answers null for a path, an operator or a function that does not fit the stored value. Null sorts below
    // every other value, so a query that went on with it would match the wrong documents. Such a query is refused here.
    internal sealed partial class LinqExpressionTranslator
    {
        /// <summary>
        /// Take the CLR result of an operation that the engine cannot compute, or refuse it when it depends on the document.
        /// </summary>
        private BsonExpression EvaluateOrRefuse(Expression node, string operation)
        {
            if (ParameterExpressionVisitor.Test(node) || ContainsServerRuntime(node)) throw Unsupported(node, operation);

            return BindCaptured(node);
        }

        /// <summary>
        /// A type that is stored as one value has no fields that a member could read.
        /// </summary>
        private void ValidateMemberOwner(MemberExpression node)
        {
            var type = node.Member.DeclaringType;

            if (_mapper.IsBuiltInConverted(type))
            {
                throw Unsupported(node, $"{type.Name}.{node.Member.Name} (a {type.Name} is stored as one value; compare the whole value, " +
                    "for example `x.Created > DateTime.Now.AddDays(-30)`, or filter in memory)");
            }
        }

        private void ValidateIndexOwner(Expression owner, object index)
        {
            var type = owner.Type;

            if (typeof(BsonValue).IsAssignableFrom(type) || _mapper.HasCustomConverter(type)) return;

            var supported = index is string ? IsDictionary(type) :
                Reflection.IsEnumerable(type) && !IsDictionary(type) && type != typeof(byte[]) && type != typeof(string);

            if (!supported) throw Unsupported(owner, $"index [{index}] of {type.Name}");
        }

        /// <summary>
        /// A string, a dictionary and a byte array are sequences for the CLR, but not for the engine.
        /// </summary>
        private bool TryTranslateScalarSequence(MethodCallExpression node, out BsonExpression result)
        {
            result = null;

            if (node.Method.DeclaringType != typeof(Enumerable) || node.Arguments.Count == 0) return false;

            var source = node.Arguments[0];

            while (source.NodeType == ExpressionType.Convert) source = ((UnaryExpression)source).Operand;

            if (_mapper.HasCustomConverter(source.Type)) return false;

            var isDictionary = IsDictionary(source.Type);

            if (isDictionary && node.Arguments.Count == 1 && node.Method.Name == nameof(Enumerable.Count))
            {
                result = Length(source);
            }
            else if (isDictionary && node.Arguments.Count == 1 && node.Method.Name == nameof(Enumerable.Any))
            {
                result = Binary(">", Length(source), Constant(0, _parameters), _context, _parameters);
            }
            else if (isDictionary || source.Type == typeof(string) || (source.Type == typeof(byte[]) && IsElementMethod(node)))
            {
                result = EvaluateOrRefuse(node, $"{node.Method.Name} of {source.Type.Name}");
            }

            return result != null;
        }

        private static bool IsElementMethod(MethodCallExpression node)
        {
            switch (node.Method.Name)
            {
                case nameof(Enumerable.ElementAt):
                case nameof(Enumerable.ElementAtOrDefault): return true;
                case nameof(Enumerable.First):
                case nameof(Enumerable.FirstOrDefault):
                case nameof(Enumerable.Last):
                case nameof(Enumerable.LastOrDefault):
                case nameof(Enumerable.Single):
                case nameof(Enumerable.SingleOrDefault): return node.Arguments.Count == 1;
                default: return false;
            }
        }

        private BsonExpression Length(Expression node) =>
            Call("LENGTH", new[] { Translate(node) }, _context, _parameters);

        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
            Justification = "Only looks for the dictionary contracts of a type that the query expression references.")]
        private static bool IsDictionary(Type type) =>
            typeof(BsonDocument).IsAssignableFrom(type) || Reflection.IsDictionary(type) || Reflection.IsDictionaryInterface(type);

        /// <summary>
        /// The conversion functions read a number or text and answer null for every other value.
        /// </summary>
        private bool IsUnsupportedConvert(MethodCallExpression node)
        {
            if (node.Method.DeclaringType != typeof(Convert)) return false;

            var parameters = node.Method.GetParameters();
            var name = node.Method.Name;

            // the base of the text
            if (parameters.Length == 2 && parameters[1].ParameterType == typeof(int)) return true;

            var type = Underlying(WithoutConversions(node.Arguments[0]).Type);

            if (_mapper.HasCustomConverter(type) || typeof(BsonValue).IsAssignableFrom(type) || type == typeof(object)) return false;

            switch (name)
            {
                case nameof(Convert.ToInt32):
                case nameof(Convert.ToInt64):
                case nameof(Convert.ToDouble):
                case nameof(Convert.ToDecimal):
                    return !(type == typeof(string) || (type.GetTypeInfo().IsEnum ? _mapper.EnumAsInteger : IsNumber(type)));
                case nameof(Convert.ToBoolean): return type != typeof(bool) && type != typeof(string);
                case nameof(Convert.ToDateTime): return type != typeof(DateTime) && type != typeof(string);
                default: return false;
            }
        }

        private bool TryRefuseOperator(BinaryExpression node, out BsonExpression result)
        {
            result = null;

            switch (node.NodeType)
            {
                case ExpressionType.And:
                case ExpressionType.Or:
                    if (Underlying(node.Type) != typeof(bool)) result = EvaluateOrRefuse(node, $"bitwise {node.NodeType}");
                    break;
                case ExpressionType.Add:
                case ExpressionType.Subtract:
                case ExpressionType.Multiply:
                case ExpressionType.Divide:
                    var left = Underlying(node.Left.Type);
                    var right = Underlying(node.Right.Type);

                    if (left == right && (left == typeof(DateTime) || left == typeof(DateTimeOffset)) && !_mapper.HasCustomConverter(left))
                    {
                        result = EvaluateOrRefuse(node, $"{left.Name} - {left.Name} (the engine has no value for a time span; compare the dates, " +
                            "for example `x.Created > DateTime.Now.AddDays(-30)`)");
                    }
                    else if (IsUserOperator(node.Method, left, right))
                    {
                        result = EvaluateOrRefuse(node, $"operator {node.NodeType} of {node.Method.DeclaringType.Name}");
                    }
                    break;
            }

            return result != null;
        }

        private bool TryRefuseConversion(UnaryExpression node, out BsonExpression result)
        {
            result = null;

            if (node.NodeType != ExpressionType.Convert && node.NodeType != ExpressionType.ConvertChecked)
            {
                if (node.NodeType != ExpressionType.TypeAs && node.NodeType != ExpressionType.UnaryPlus &&
                    node.NodeType != ExpressionType.Quote && node.NodeType != ExpressionType.Unbox)
                    throw Unsupported(node, node.NodeType.ToString());

                if (node.Method != null && IsUserOperator(node.Method, Underlying(node.Operand.Type), Underlying(node.Type)))
                    result = EvaluateOrRefuse(node, $"operator {node.NodeType} of {node.Method.DeclaringType.Name}");

                return result != null;
            }

            var from = Underlying(node.Operand.Type);
            var to = Underlying(node.Type);
            var stored = Underlying(WithoutConversions(node).Type);

            // (int)(Level)x.Number: the enum in between changes nothing
            if (IsNumber(stored) && from.GetTypeInfo().IsEnum && IsNumber(to))
            {
                result = Translate(WithoutConversions(node));
                return true;
            }

            // the engine reads a number as an enum, but a captured one must be bound by its name
            if (IsNumber(stored) && to.GetTypeInfo().IsEnum && ParameterExpressionVisitor.Test(node)) return false;

            if (IsUnsupportedConversion(node)) result = EvaluateOrRefuse(node, $"({to.Name}){stored.Name}");

            return result != null;
        }

        // the left side takes the type of the result, with or without a conversion in the tree
        private bool IsUnsupportedCoalesce(BinaryExpression node) =>
            (IsText(Underlying(WithoutConversions(node.Left).Type)) && IsNumber(Underlying(node.Type))) ||
            (node.Conversion?.Body is UnaryExpression conversion && IsUserOperator(conversion.Method, Underlying(node.Left.Type), Underlying(node.Type)));

        private bool IsUnsupportedConversion(UnaryExpression node)
        {
            var from = Underlying(node.Operand.Type);
            var to = Underlying(node.Type);
            var stored = Underlying(WithoutConversions(node).Type);

            // a char and an enum that is stored by name are text
            return IsText(stored) ? IsNumber(to) :
                (IsNumber(stored) && IsText(to)) || (IsFraction(from) && IsNumber(to) && !IsFraction(to)) ||
                IsUserOperator(node.Method, from, to);
        }

        /// <summary>
        /// Whether a conversion of a fraction to a whole number has a function. It must run in the engine: without it the
        /// comparison would see the fraction.
        /// </summary>
        private static bool TryGetWholeNumberFunction(UnaryExpression node, out string function)
        {
            var to = Underlying(node.Type);

            function = to == typeof(int) ? "INT32" : to == typeof(long) ? "INT64" : null;

            return function != null && IsFraction(Underlying(node.Operand.Type)) &&
                (node.NodeType == ExpressionType.Convert || node.NodeType == ExpressionType.ConvertChecked);
        }

        /// <summary>
        /// The compiler compares chars as numbers, but they are stored as text. Compare the text instead.
        /// </summary>
        private void CompareChars(ref Expression left, ref Expression right)
        {
            var leftChar = ConvertedChar(left);
            var rightChar = ConvertedChar(right);

            if (leftChar != null && rightChar != null)
            {
                left = leftChar;
                right = rightChar;
            }
            else if (leftChar != null && !ParameterExpressionVisitor.Test(right))
            {
                left = leftChar;
                right = CharConstant(right);
            }
            else if (rightChar != null && !ParameterExpressionVisitor.Test(left))
            {
                right = rightChar;
                left = CharConstant(left);
            }
        }

        private Expression ConvertedChar(Expression node)
        {
            var source = WithoutConversions(node);

            return source != node && Underlying(source.Type) == typeof(char) && IsNumber(Underlying(node.Type)) && IsText(typeof(char)) &&
                ParameterExpressionVisitor.Test(source) ? source : null;
        }

        private static Expression CharConstant(Expression node)
        {
            var value = Capture(node);

            // a number that is no char equals none
            return value == null || value is FailedCapture ? Expression.Constant(value) :
                Expression.Constant(System.Convert.ToDecimal(value) is var code && code >= char.MinValue && code <= char.MaxValue ?
                    ((char)code).ToString() : value);
        }

        /// <summary>
        /// Whether the CLR calls an operator that the application defined for a type that is stored as a document.
        /// </summary>
        private bool IsUserOperator(MethodInfo method, Type left, Type right)
        {
            if (method == null) return false;

            var type = method.DeclaringType;

            // the span overloads of a method convert an array; the engine reads the array
            if (type.Namespace == nameof(System) && (type.Name == "Span`1" || type.Name == "ReadOnlySpan`1")) return false;

            return type != typeof(decimal) && type != typeof(string) && type != typeof(DateTime) && type != typeof(DateTimeOffset) &&
                type != typeof(TimeSpan) && type.GetTypeInfo().Assembly != typeof(BsonValue).GetTypeInfo().Assembly &&
                !_mapper.HasCustomConverter(left) && !_mapper.HasCustomConverter(right);
        }

        private bool IsText(Type type) =>
            (type == typeof(char) || (type.GetTypeInfo().IsEnum && !_mapper.EnumAsInteger)) && !_mapper.HasCustomConverter(type);

        private static bool IsFraction(Type type) => type == typeof(double) || type == typeof(float) || type == typeof(decimal);

        private static bool IsNumber(Type type)
        {
            if (type.GetTypeInfo().IsEnum) return false;

            var code = Type.GetTypeCode(type);

            return code >= TypeCode.SByte && code <= TypeCode.Decimal;
        }

        private static Type Underlying(Type type) => Nullable.GetUnderlyingType(type) ?? type;

        private static Expression WithoutConversions(Expression node)
        {
            while (node.NodeType == ExpressionType.Convert || node.NodeType == ExpressionType.ConvertChecked)
                node = ((UnaryExpression)node).Operand;

            return node;
        }
    }
}
