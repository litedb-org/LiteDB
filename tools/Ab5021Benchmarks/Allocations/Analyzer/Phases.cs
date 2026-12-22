namespace AllocAnalyzer;

/// <summary>
/// Classifies an allocation stack (innermost frame first) into the phase that caused it.
/// BSON object-model frames (BsonValue, BsonDocument, BsonArray, ObjectId, extension helpers) are
/// neutral: the first non-neutral LiteDB frame outward decides, so a BsonValue boxed while the
/// mapper builds a document counts as mapping and one built while decoding a page counts as codec.
/// </summary>
internal static class Phases
{
    private static readonly (string Category, string[] Prefixes)[] Rules =
    {
        ("linq", new[] { "LiteDB.LinqExpressionVisitor", "LiteDB.Linq", "LiteDB.BsonMapper.GetExpression", "LiteDB.BsonMapper.GetIndexExpression",
            "LiteDB.LiteQueryable", "LiteDB.TypeResolver", "LiteDB.ParameterExpressionVisitor" }),
        ("mapping", new[] { "LiteDB.BsonMapper", "LiteDB.EntityMapper", "LiteDB.MemberMapper", "LiteDB.Reflection", "LiteDB.Generated.",
            "LiteDB.GeneratedEntityMap", "LiteDB.GeneratedScalarConverter", "LiteDB.GeneratedExecution" }),
        ("expression", new[] { "LiteDB.BsonExpression", "LiteDB.Tokenizer", "LiteDB.Token", "LiteDB.ExpressionContext", "LiteDB.Query.",
            "LiteDB.SharedLogicalExpression", "LiteDB.Expression" }),
        ("bson-codec", new[] { "LiteDB.Engine.BufferReader", "LiteDB.Engine.BufferWriter", "LiteDB.Engine.DataService", "LiteDB.BsonSerializer",
            "LiteDB.Engine.BsonReader", "LiteDB.Engine.BsonWriter", "LiteDB.BufferReader", "LiteDB.BufferWriter" }),
        ("query", new[] { "LiteDB.Engine.Query", "LiteDB.Engine.BasePipe", "LiteDB.Engine.QueryPipe", "LiteDB.Engine.GroupByPipe",
            "LiteDB.Engine.Sort", "LiteDB.Engine.Index", "LiteDB.Engine.Lookup", "LiteDB.Engine.DocumentLookup",
            "LiteDB.Engine.DatafileLookup", "LiteDB.Engine.IndexLookup", "LiteDB.Engine.BsonDataReader", "LiteDB.BsonDataReader" }),
        ("engine", new[] { "LiteDB.Engine." }),
        ("client", new[] { "LiteDB." })
    };

    private static readonly string[] Neutral =
    {
        "LiteDB.BsonValue", "LiteDB.BsonDocument", "LiteDB.BsonArray", "LiteDB.ObjectId", "LiteDB.LiteException", "LiteDB.Constants"
    };

    public static string Classify(List<string> frames)
    {
        foreach (var frame in frames)
        {
            if (!IsLiteDb(frame) || IsNeutral(frame)) continue;
            if (frame.StartsWith("LiteDB.Engine.IndexService", StringComparison.Ordinal)) return "engine";
            foreach (var (category, prefixes) in Rules)
            {
                if (prefixes.Any(prefix => frame.StartsWith(prefix, StringComparison.Ordinal))) return category;
            }
        }
        if (frames.Any(IsLiteDb)) return "bson-model";
        return frames.Any(f => f.StartsWith("System.Linq.Expressions", StringComparison.Ordinal)) ? "user-expression-tree" : "outside-litedb";
    }

    /// <summary>The innermost LiteDB frame and its nearest LiteDB caller.</summary>
    public static string Site(List<string> frames)
    {
        var lite = frames.Where(IsLiteDb).Take(2).ToArray();
        if (lite.Length == 0) return frames.Count > 0 ? "[outside] " + frames[0] : "[no stack]";
        var bcl = frames.Count > 0 && !IsLiteDb(frames[0]) ? frames[0] + " <- " : "";
        return bcl + string.Join(" <- ", lite);
    }

    private static bool IsLiteDb(string frame) => frame.StartsWith("LiteDB.", StringComparison.Ordinal);

    private static bool IsNeutral(string frame) =>
        Neutral.Any(prefix => frame.StartsWith(prefix, StringComparison.Ordinal) &&
            !frame.StartsWith("LiteDB.BsonDocument.Serialize", StringComparison.Ordinal)) ||
        frame.Contains("Extensions.", StringComparison.Ordinal);
}
