using LiteDB;

namespace AllocationReport;

internal sealed record Sizes(int Seed, int Writes, int Points);

/// <summary>
/// Seeds the read collections and lists the scenarios of one API in a fixed order. A process measures
/// one API only: index node levels come from one process-wide, constant-seeded generator, so only a
/// process that performs the same inserts builds the same skip lists. With several APIs in one process each
/// one writes to differently shaped indexes, and even delete_single (no mapping) differed by up to 25%.
/// </summary>
internal static class Catalog
{
    public static List<Scenario> Build(LiteDatabase db, Sizes sizes, string api)
    {
        var list = new List<Scenario>();
        list.AddRange(Entity(db, sizes, api, "small", Data.Small, Data.ToDocument, Queries.Small, transactions: true));
        list.AddRange(Entity(db, sizes, api, "medium", Data.Medium, Data.ToDocument, Queries.Medium, transactions: false));
        list.AddRange(Entity(db, sizes, api, "heavy", Data.Heavy, Data.ToDocument, Queries.Heavy, transactions: false));
        return list;
    }

    private static IEnumerable<Scenario> Entity<T>(LiteDatabase db, Sizes sizes, string api, string entity, Func<int, Random, T> make,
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

        // One document: an index walk of one step, so the rest is the fixed cost of a query.
        var singleName = "single_" + entity;
        db.GetCollection<T>(singleName).Insert(make(1, random));

        var writeName = "w_" + entity;
        Index(db, writeName);
        var scenarios = new List<Scenario>();
        switch (api)
        {
            case "doc":
                scenarios.AddRange(ReadScenarios.Documents(entity, seedName, db, db.GetCollection(seedName), db.GetCollection(singleName),
                    sizes.Seed, sizes.Points, atLeast990, atLeast500, min, transactions));
                scenarios.AddRange(WriteScenarios.Documents(entity, db, db.GetCollection(writeName),
                    (id, r) => toDocument(make(id, r)), sizes.Writes));
                break;
            case "mapped":
                scenarios.AddRange(ReadScenarios.Typed(api, entity, db, db.GetCollection<T>(seedName), db.GetCollection<T>(singleName),
                    queries, sizes.Seed, sizes.Points, atLeast990, atLeast500, min));
                scenarios.AddRange(WriteScenarios.Typed(api, entity, db, db.GetCollection<T>(writeName), make, sizes.Writes));
                break;
#if DEV
            case "generated":
                scenarios.AddRange(ReadScenarios.Typed(api, entity, db, db.GetGeneratedCollection<T>(seedName),
                    db.GetGeneratedCollection<T>(singleName), queries, sizes.Seed, sizes.Points, atLeast990, atLeast500, min));
                scenarios.AddRange(WriteScenarios.Typed(api, entity, db, db.GetGeneratedCollection<T>(writeName), make, sizes.Writes));
                break;
#endif
            default:
                throw new ArgumentException("Unknown --api: " + api);
        }
        return scenarios;
    }

    private static void Index(LiteDatabase db, string collection)
    {
        db.GetCollection(collection).EnsureIndex("Key", BsonExpression.Create("$.Key"), true);
    }
}
