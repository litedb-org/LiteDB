using System.Reflection;
using LiteDB;

namespace SpeedReport;

/// <summary>
/// Parses expression text with LiteDB's internal parser, without the compilation that BsonExpression.Create adds.
/// 5.0.21 and v6 have the same internal members. Reflection adds well under a microsecond per call.
/// </summary>
internal sealed class ParseOnly
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly ConstructorInfo _tokenizer;
    private readonly ConstructorInfo _context;
    private readonly MethodInfo _parse;
    private readonly object _root;
    private readonly PropertyInfo _right;
    private readonly FieldInfo _scalar;

    public ParseOnly()
    {
        var library = typeof(BsonExpression).Assembly;
        Type Internal(string name) => library.GetType("LiteDB." + name, throwOnError: true)!;
        _tokenizer = Internal("Tokenizer").GetConstructor(Any, new[] { typeof(string) })!;
        _context = Internal("ExpressionContext").GetConstructor(Any, Type.EmptyTypes)!;
        _parse = Internal("BsonExpressionParser").GetMethod("ParseFullExpression", Any)!;
        _root = Enum.Parse(Internal("DocumentScope"), "Root");
        _right = typeof(BsonExpression).GetProperty("Right", Any)!;
        _scalar = typeof(BsonExpression).GetField("_funcScalar", Any)!;
    }

    public BsonExpression Parse(string text) => (BsonExpression)_parse.Invoke(null,
        new[] { _tokenizer.Invoke(new object[] { text }), _context.Invoke(null), new BsonDocument(), _root })!;

    /// <summary>A comparison whose right side returns its value directly and whose own evaluation throws.</summary>
    public BsonExpression WithoutCompiling(string text, int value)
    {
        var expression = Parse(text);
        _scalar.SetValue(_right.GetValue(expression), Evaluator(new Constant(value), nameof(Constant.Get)));
        _scalar.SetValue(expression, Evaluator(new Constant(value), nameof(Constant.Refuse)));
        return expression;
    }

    private Delegate Evaluator(Constant target, string method) => Delegate.CreateDelegate(_scalar.FieldType, target, method);

    private sealed class Constant
    {
        private readonly BsonValue _value;
        public Constant(int value) => _value = value;

        public BsonValue Get(IEnumerable<BsonDocument> source, BsonDocument root, BsonValue current, Collation collation,
            BsonDocument parameters) => _value;

        public BsonValue Refuse(IEnumerable<BsonDocument> source, BsonDocument root, BsonValue current, Collation collation,
            BsonDocument parameters) => throw new InvalidOperationException("The predicate was executed");
    }
}
