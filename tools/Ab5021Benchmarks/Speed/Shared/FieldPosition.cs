using AllocationReport;
using LiteDB;

namespace SpeedReport;

/// <summary>
/// Counts and projects one field of heavy documents that is stored near the front in one collection and last in the
/// other. The contents are the same, so a difference between the two is the cost of the bytes behind the field.
/// </summary>
internal static class FieldPosition
{
    public static IEnumerable<Scenario> Build(LiteDatabase db, Sizes sizes)
    {
        var random = new Random(5021);
        var early = Enumerable.Range(1, sizes.Seed).Select(id => Data.ToDocument(Data.Heavy(id, random))).ToArray();
        var late = early.Select(document => new BsonDocument(document.Where(x => x.Key != "Value")
            .Append(new KeyValuePair<string, BsonValue>("Value", document["Value"])).ToDictionary(x => x.Key, x => x.Value))).ToArray();
        var expected = early.Count(document => document["Value"].AsInt32 >= 500);
        var sum = early.Sum(document => (long)document["Value"].AsInt32);
        foreach (var (name, documents, position) in new[] { ("early", early, 2), ("late", late, 7) })
        {
            var col = db.GetCollection(name);
            Check.That(col.Insert(documents) == documents.Length, "seed count");
            db.Checkpoint();
            Check.That(col.FindAll().All(document => document.Keys.ToList().IndexOf("Value") == position), "stored field order");
            yield return new Scenario($"count_{name}_field", sizes.Scans, sizes.Seed, _ =>
            {
                for (var i = 0; i < sizes.Scans; i++) Check.That(col.Count(Query.GTE("Value", 500)) == expected, "count");
            });
            yield return new Scenario($"projection_{name}_field", sizes.Scans, sizes.Seed, _ =>
            {
                for (var i = 0; i < sizes.Scans; i++)
                    Check.That(col.Query().Select(BsonExpression.Create("$.Value")).ToEnumerable()
                        .Sum(document => (long)document["Value"].AsInt32) == sum, "projection");
            });
        }
    }
}
