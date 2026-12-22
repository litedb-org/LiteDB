using LiteDB;

namespace AllocationReport;

internal sealed record Sizes(int Seed, int Writes, int Points);

/// <summary>Seeds the read collections and lists every scenario in a fixed order.</summary>
internal static class Catalog
{
    public static List<Scenario> Build(LiteDatabase db, Sizes sizes)
    {
        var list = new List<Scenario>();
        list.AddRange(Entity(db, sizes, "small", Data.Small, Data.ToDocument, Queries.Small, transactions: true));
        list.AddRange(Entity(db, sizes, "medium", Data.Medium, Data.ToDocument, Queries.Medium, transactions: false));
        list.AddRange(Entity(db, sizes, "heavy", Data.Heavy, Data.ToDocument, Queries.Heavy, transactions: false));
        return list;
    }

    private static IEnumerable<Scenario> Entity<T>(LiteDatabase db, Sizes sizes, string entity, Func<int, Random, T> make,
        Func<T, BsonDocument> toDocument, TypedQueries<T> queries, bool transactions)
    {
        var seedName = "seed_" + entity;
        var random = new Random(5021);
        var seed = Enumerable.Range(1, sizes.Seed).Select(id => make(id, random)).ToArray();
        Index(db, seedName);
        var seedCollection = db.GetCollection<T>(seedName);
        Check.That(db.BeginTrans(), "begin seed");
        Check.That(seedCollection.Insert(seed) == seed.Length, "seed count");
        Check.That(db.Commit(), "commit seed");
        db.Checkpoint();

        var atLeast990 = seed.Count(x => queries.Value(x) >= 990);
        var atLeast500 = seed.Count(x => queries.Value(x) >= 500);
        var min = seed.Min(queries.Value);

        var scenarios = new List<Scenario>();
        scenarios.AddRange(ReadScenarios.Documents(entity, seedName, db, db.GetCollection(seedName), sizes.Seed, sizes.Points,
            atLeast990, atLeast500, min, transactions));
        scenarios.AddRange(ReadScenarios.Typed("mapped", entity, db.GetCollection<T>(seedName), queries, sizes.Seed, sizes.Points,
            atLeast990, atLeast500, min));
#if DEV
        scenarios.AddRange(ReadScenarios.Typed("generated", entity, db.GetGeneratedCollection<T>(seedName), queries, sizes.Seed,
            sizes.Points, atLeast990, atLeast500, min));
#endif

        Index(db, "w_doc_" + entity);
        scenarios.AddRange(WriteScenarios.Documents(entity, db, db.GetCollection("w_doc_" + entity),
            (id, r) => toDocument(make(id, r)), sizes.Writes));
        Index(db, "w_mapped_" + entity);
        scenarios.AddRange(WriteScenarios.Typed("mapped", entity, db, db.GetCollection<T>("w_mapped_" + entity), make, sizes.Writes));
#if DEV
        Index(db, "w_generated_" + entity);
        scenarios.AddRange(WriteScenarios.Typed("generated", entity, db, db.GetGeneratedCollection<T>("w_generated_" + entity),
            make, sizes.Writes));
#endif
        return scenarios;
    }

    private static void Index(LiteDatabase db, string collection)
    {
        db.GetCollection(collection).EnsureIndex("Key", BsonExpression.Create("$.Key"), true);
    }
}
