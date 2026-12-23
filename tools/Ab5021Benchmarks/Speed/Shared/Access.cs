using AllocationReport;
using LiteDB;

namespace SpeedReport;

/// <summary>
/// The operations of one API over one collection, each written the way user code of that API writes it:
/// BsonDocument collections use Query.* and expression text, typed collections use lambdas.
/// </summary>
internal sealed class Access<T>
{
    public required ILiteCollection<T> Collection { get; init; }
    public required Func<T, int> Id { get; init; }
    public required Func<T, int> Value { get; init; }

    /// <summary>Null for BsonDocument collections, which have no property to name in a lambda.</summary>
    public Func<int, T>? FindByKeyLinq { get; init; }
    public required Func<int, IEnumerable<T>> WhereValueAtLeast { get; init; }
    public required Func<int, int> CountValueAtLeast { get; init; }
    public required Func<List<T>> FirstTenByValue { get; init; }
    public required Func<IEnumerable<int>> ProjectValue { get; init; }

    public static Access<T> Typed(ILiteCollection<T> col, TypedQueries<T> q) => new()
    {
        Collection = col,
        Id = q.Id,
        Value = q.Value,
        FindByKeyLinq = key => col.FindOne(q.KeyEquals(key)),
        WhereValueAtLeast = value => col.Find(q.ValueAtLeast(value)),
        CountValueAtLeast = value => col.Count(q.ValueAtLeast(value)),
        FirstTenByValue = () => col.Query().OrderBy(q.ValueOf()).Limit(10).ToList(),
        ProjectValue = () => col.Query().Select(q.ValueOf()).ToEnumerable()
    };

    public static Access<BsonDocument> Documents(ILiteCollection<BsonDocument> col) => new()
    {
        Collection = col,
        Id = doc => doc["_id"].AsInt32,
        Value = doc => doc["Value"].AsInt32,
        WhereValueAtLeast = value => col.Find(Query.GTE("Value", value)),
        CountValueAtLeast = value => col.Count(Query.GTE("Value", value)),
        FirstTenByValue = () => col.Query().OrderBy(BsonExpression.Create("$.Value")).Limit(10).ToList(),
        ProjectValue = () => col.Query().Select(BsonExpression.Create("$.Value")).ToEnumerable().Select(doc => doc["Value"].AsInt32)
    };
}
