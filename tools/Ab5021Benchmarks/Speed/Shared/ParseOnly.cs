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

    public ParseOnly()
    {
        var library = typeof(BsonExpression).Assembly;
        Type Internal(string name) => library.GetType("LiteDB." + name, throwOnError: true)!;
        _tokenizer = Internal("Tokenizer").GetConstructor(Any, new[] { typeof(string) })!;
        _context = Internal("ExpressionContext").GetConstructor(Any, Type.EmptyTypes)!;
        _parse = Internal("BsonExpressionParser").GetMethod("ParseFullExpression", Any)!;
        _root = Enum.Parse(Internal("DocumentScope"), "Root");
    }

    public BsonExpression Parse(string text) => (BsonExpression)_parse.Invoke(null,
        new[] { _tokenizer.Invoke(new object[] { text }), _context.Invoke(null), new BsonDocument(), _root })!;
}
