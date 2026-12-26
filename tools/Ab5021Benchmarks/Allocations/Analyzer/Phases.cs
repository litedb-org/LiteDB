namespace AllocAnalyzer;

/// <summary>
/// Classifies an allocation stack (innermost frame first) into the phase that caused it.
/// Helper frames that many phases share (BSON object model, page slices, extensions) are neutral: the first
/// non-neutral LiteDB frame outward decides, so a BsonValue boxed while the mapper builds a document counts
/// as mapping, one built while decoding a page counts as codec, and the slice an index walk takes from a
/// page counts as index.
/// </summary>
internal static class Phases
{
    // First match wins; more specific prefixes come first. Prefixes match "LiteDB.[Engine.]<type>".
    private static readonly (string Phase, string[] Prefixes)[] Rules =
    {
        // client side
        ("mapping", new[] { "BsonMapper.Serialize", "BsonMapper.Deserialize", "BsonMapper.ToDocument", "BsonMapper.ToObject", "GeneratedEntityMap",
            "GeneratedScalarConverter", "GeneratedExecutionOptions", "Generated.", "EntityMapper", "MemberMapper", "Reflection" }),
        ("linq", new[] { "Linq", "BsonMapper.GetExpression", "BsonMapper.GetIndexExpression", "BsonMapper.GetGenerated", "ParameterExpressionVisitor",
            "BsonMapper.TranslateExpression" }),
        ("mapping", new[] { "BsonMapper" }),
        ("client", new[] { "LiteCollection", "GeneratedLiteCollection", "LiteQueryable", "LiteDatabase", "BsonDataReader", "EngineFacade",
            "Engine.EngineFacade", "Engine.BsonDataReader", "Transaction.", "LiteTransaction", "TransactionHandles", "HandleCall" }),
        ("expression", new[] { "BsonExpression", "Tokenizer", "Token", "Expression", "Query.", "Query+", "Query", "ParsedExpressionCache",
            "CompiledExpressionCache", "Sql", "Engine.Sql", "Engine.BsonExpression", "ArgumentRewriter" }),
        // page bytes <-> document
        ("codec", new[] { "Engine.BufferReader", "Engine.BufferWriter", "Engine.BsonElementReader", "Engine.DocumentStorageCodec",
            "Engine.CompactDocument", "Engine.SchemaCatalog", "Engine.StorageSchema", "Engine.SchemaPage", "Engine.Snapshot.CommitSchemas",
            "Engine.Snapshot.ShouldPrepareCompact", "Engine.Snapshot.IsScalar", "Engine.Snapshot.LoadSchemas", "Engine.Snapshot.get_Schemas",
            "Engine.Borrowed", "Engine.BsonFieldNameCache", "BsonFieldNameCache", "BsonSerializer", "BsonReader", "Engine.BsonReader" }),
        ("data-blocks", new[] { "Engine.DataService", "Engine.DataBlock", "Engine.DataPage" }),
        ("index", new[] { "Engine.IndexService", "Engine.IndexNode", "Engine.IndexPage", "Engine.VectorIndex" }),
        ("query-plan", new[] { "Engine.QueryOptimization", "Engine.QueryPlan", "Engine.IndexCost", "Engine.QueryExecutor", "Engine.CursorInfo",
            "Engine.OrderBy", "Engine.Select", "Engine.GroupBy", "Engine.RowAggregate", "Engine.Scalar", "Engine.LiteEngine.Query" }),
        ("query-pipe", new[] { "Engine.BasePipe", "Engine.QueryPipe", "Engine.GroupByPipe", "Engine.IndexAggregatePipe", "Engine.DatafileLookup",
            "Engine.IndexLookup", "Engine.DocumentCache", "Engine.Index", "Engine.Sort", "Engine.TopNSort", "Engine.LikePrefixRange" }),
        ("commit", new[] { "Engine.TransactionService.Commit", "Engine.TransactionService.PersistDirtyPages", "Engine.TransactionService+<>c",
            "Engine.DiskService", "Engine.Wal", "Engine.HeaderPage", "Engine.PageAllocation", "Engine.Checkpoint", "Engine.ChecksummedWal",
            "Engine.PageChecksum", "Engine.TransactionPageCleanup", "Engine.DataChecksumPolicy" }),
        ("pages", new[] { "Engine.Snapshot", "Engine.DiskReader", "Engine.MemoryCache", "Engine.PageBuffer", "Engine.PageFrame", "Engine.CollectionPage",
            "Engine.CollectionService", "Engine.CollectionIndex", "Engine.StreamPool", "Engine.Stream" }),
        ("transaction", new[] { "Engine.Transaction", "Engine.LockService", "Engine.CollectionLock", "Engine.LiteEngine.AutoTransaction",
            "Engine.LiteEngine.BeginTrans", "Engine.LiteEngine.Commit" }),
        ("engine-op", new[] { "Engine.", "" })
    };

    private static readonly string[] Neutral =
    {
        "BsonValue", "BsonDocument", "BsonArray", "BsonVector", "ObjectId", "LiteException", "Constants", "BufferSlice", "StringEncoding",
        "BsonNumberComparison", "Collation", "Result", "Engine.BasePage", "Engine.PageAddress", "Utils."
    };

    public static string Classify(List<string> frames)
    {
        foreach (var frame in frames)
        {
            if (!IsLiteDb(frame) || IsNeutral(frame)) continue;
            var name = frame["LiteDB.".Length..];
            foreach (var (phase, prefixes) in Rules)
            {
                if (prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))) return phase;
            }
        }
        if (frames.Any(IsLiteDb)) return "bson-model";
        return frames.Any(f => f.StartsWith("System.Linq.Expressions", StringComparison.Ordinal)) ? "caller-expression-tree" : "caller";
    }

    /// <summary>The innermost LiteDB frame and its two nearest LiteDB callers.</summary>
    public static string Site(List<string> frames)
    {
        var lite = frames.Where(IsLiteDb).Take(3).Select(f => f["LiteDB.".Length..]).ToArray();
        if (lite.Length == 0) return frames.Count > 0 ? "[caller] " + frames[0] : "[no stack]";
        var bcl = frames.Count > 0 && !IsLiteDb(frames[0]) ? frames[0] + " <- " : "";
        return bcl + string.Join(" <- ", lite);
    }

    /// <summary>Every distinct LiteDB method on the stack; the allocation counts once for each of them.</summary>
    public static IEnumerable<string> Methods(List<string> frames) => frames.Where(IsLiteDb).Select(f => f["LiteDB.".Length..]).Distinct();

    private static bool IsLiteDb(string frame) => frame.StartsWith("LiteDB.", StringComparison.Ordinal);

    private static bool IsNeutral(string frame) =>
        Neutral.Any(prefix => frame.AsSpan("LiteDB.".Length).StartsWith(prefix, StringComparison.Ordinal)) ||
        frame.Contains("Extensions.", StringComparison.Ordinal);
}
