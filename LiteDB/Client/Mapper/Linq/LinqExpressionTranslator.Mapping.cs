using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.RegularExpressions;

namespace LiteDB
{
    internal sealed partial class LinqExpressionTranslator
    {
        private static readonly Dictionary<Type, ITypeResolver> _resolvers = new Dictionary<Type, ITypeResolver>
        {
            [typeof(BsonValue)] = new BsonValueResolver(),
            [typeof(BsonArray)] = new BsonValueResolver(),
            [typeof(BsonDocument)] = new BsonValueResolver(),
            [typeof(BsonVector)] = new BsonValueResolver(),
            [typeof(Convert)] = new ConvertResolver(),
            [typeof(DateTime)] = new DateTimeResolver(),
            [typeof(Int32)] = new NumberResolver("INT32"),
            [typeof(Int64)] = new NumberResolver("INT64"),
            [typeof(Decimal)] = new NumberResolver("DECIMAL"),
            [typeof(Double)] = new NumberResolver("DOUBLE"),
            [typeof(ICollection)] = new ICollectionResolver(),
            [typeof(IGrouping<,>)] = new GroupingResolver(),
            [typeof(Enumerable)] = new EnumerableResolver(),
            [typeof(MemoryExtensions)] = new MemoryExtensionsResolver(),
            [typeof(Guid)] = new GuidResolver(),
            [typeof(Math)] = new MathResolver(),
            [typeof(Regex)] = new RegexResolver(),
            [typeof(ObjectId)] = new ObjectIdResolver(),
            [typeof(String)] = new StringResolver(),
            [typeof(Nullable)] = new NullableResolver()
        };

        /// <summary>
        /// Members of a captured vector are ordinary CLR values; those of a stored vector have no translation.
        /// </summary>
        private static bool TryGetResolver(Expression node, Type declaringType, out ITypeResolver typeResolver)
        {
            typeResolver = null;

            return (declaringType != typeof(BsonVector) || ParameterExpressionVisitor.Test(node)) &&
                TryGetResolver(declaringType, out typeResolver);
        }

        private static bool TryGetResolver(Type declaringType, out ITypeResolver typeResolver)
        {
            // get method declaring type - if is from any kind of list, read as Enumerable
            var isGrouping = declaringType?.IsGenericType == true && declaringType.GetGenericTypeDefinition() == typeof(IGrouping<,>);
            var isCollection = Reflection.IsCollection(declaringType);
            var isEnumerable = Reflection.IsEnumerable(declaringType);
            var isNullable = Reflection.IsNullable(declaringType);

            var type =
                isGrouping ? typeof(IGrouping<,>) :
                isCollection ? typeof(ICollection) :
                isEnumerable ? typeof(Enumerable) :
                isNullable ? typeof(Nullable) :
                declaringType;

            return _resolvers.TryGetValue(type, out typeResolver);
        }

        private static string Operator(ExpressionType nodeType)
        {
            switch (nodeType)
            {
                case ExpressionType.Add: return "+";
                case ExpressionType.Multiply: return "*";
                case ExpressionType.Subtract: return "-";
                case ExpressionType.Divide: return "/";
                case ExpressionType.Equal: return "=";
                case ExpressionType.NotEqual: return "!=";
                case ExpressionType.GreaterThan: return ">";
                case ExpressionType.GreaterThanOrEqual: return ">=";
                case ExpressionType.LessThan: return "<";
                case ExpressionType.LessThanOrEqual: return "<=";
                case ExpressionType.And: return "AND";
                case ExpressionType.AndAlso: return "AND";
                case ExpressionType.Or: return "OR";
                case ExpressionType.OrElse: return "OR";
            }

            throw new NotSupportedException($"Operator not supported {nodeType}");
        }

        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
            Justification = "Runtime metadata is accessed only outside generated mode, through the annotated BsonMapper LINQ APIs.")]
        private string ResolveMember(MemberInfo member, Type mappedType, bool isNested, out MemberMapper memberMapper)
        {
            var name = member.Name;

            // checks if parent field are not DbRef (checks for same dataType)
            var isParentDbRef = _dbRefType != null && member.DeclaringType.IsAssignableFrom(_dbRefType);

            // get class entity from mapper
            var entity = _useGeneratedMappers ? _mapper.GetGeneratedEntityMapper(mappedType, isNested) : _mapper.GetEntityMapper(mappedType);
            entity.WaitForInitialization();

            // get mapped field from entity
            var field = entity.FindMember(member);

            memberMapper = field ?? throw new NotSupportedException($"Member {name} not found on BsonMapper for type {mappedType}.");
            // define if this field are DbRef (child will need check parent)
            _dbRefType = field.IsDbRef ? field.UnderlyingType : null;

            // if parent call is DbRef and are calling _id field, rename to $id
            var fieldName = _useGeneratedMappers ? field.FieldName : _mapper.ResolveAbstractIdField(entity, field);
            MemberGuards?.Add(new LinqMemberGuard(_useGeneratedMappers ? null : _mapper, entity, field, member, fieldName));
            return isParentDbRef && fieldName == "_id" ? "$id" : fieldName;
        }

        /// <summary>
        /// Whether an expression gives an entity that another one holds. Such a document can have members that the
        /// documents of the collection do not have, although the type is the same.
        /// </summary>
        private bool IsHeld(Expression node)
        {
            var entity = _root.Type.IsConstructedGenericType && _root.Type.GetGenericTypeDefinition() == typeof(IGrouping<,>) ?
                _root.Type.GetGenericArguments()[1] : _root.Type;
            return node.Type != entity || IsReachedThroughMember(node);
        }

        private bool IsReachedThroughMember(Expression node)
        {
            switch (node)
            {
                case MemberExpression member: return !TryGetResolver(member.Member.DeclaringType, out _);
                case UnaryExpression unary: return IsReachedThroughMember(unary.Operand);
                case BinaryExpression { NodeType: ExpressionType.ArrayIndex } item: return IsReachedThroughMember(item.Left);
                case MethodCallExpression call:
                    var source = call.Object ?? call.Arguments.FirstOrDefault();
                    return source != null && IsReachedThroughMember(source);
                default: return false;
            }
        }

        /// <summary>
        /// Reads a member by reflection. A boxed <see cref="Nullable{T}"/> is its value or null, and Native AOT has no code
        /// to read its own members from there.
        /// </summary>
        internal static object ReadMember(MemberInfo member, object target)
        {
            if (member is FieldInfo field) return field.GetValue(target);
            if (member.DeclaringType.IsGenericType && member.DeclaringType.GetGenericTypeDefinition() == typeof(Nullable<>))
            {
                if (member.Name == nameof(Nullable<int>.HasValue)) return target != null;
                return target ?? throw new InvalidOperationException("Nullable object must have a value.");
            }
            return ((PropertyInfo)member).GetValue(target);
        }

        internal static object Evaluate(Expression expression, params Type[] validTypes)
        {
            object value;
            if (expression is ConstantExpression constant)
            {
                value = constant.Value;
            }
            else if (expression is MemberExpression member)
            {
                var target = member.Expression == null ? null : Evaluate(member.Expression);
                value = ReadMember(member.Member, target);
            }
            else
            {
                // Compile(bool) does not exist on .NET Framework 4.6.2, and its interpreter cannot call methods
                // with span parameters. Compile() interprets by itself where the runtime has no dynamic code.
                value = Expression.Lambda<Func<object>>(Expression.Convert(expression, typeof(object)))
                    .Compile().DynamicInvoke();
            }
            if (validTypes.Length > 0 && (value == null || !validTypes.Contains(value.GetType())))
                throw new NotSupportedException($"Expression {expression} must return one of: {string.Join(", ", validTypes.Select(x => x.Name))}");
            return value;
        }
    }
}
