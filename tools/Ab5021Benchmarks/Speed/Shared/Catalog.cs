using AllocationReport;
using LiteDB;

namespace SpeedReport;

/// <summary>Seeds the read collection and lists the scenarios of one document set and API in a fixed order.</summary>
internal static class Catalog
{
    public const string ReadName = "seed";
    private const string WriteName = "writes";

    public static IEnumerable<Scenario> Build(LiteDatabase db, string set, string api, Sizes sizes)
    {
        switch (set)
        {
            case "small": return Entity(db, api, sizes, Data.Small, Data.ToDocument, Queries.Small);
            case "medium": return Entity(db, api, sizes, Data.Medium, Data.ToDocument, Queries.Medium);
            case "heavy": return Entity(db, api, sizes, Data.Heavy, Data.ToDocument, Queries.Heavy);
            case "lookup":
                Check.That(api == "mapped", "the lookup set measures runtime-mapped small documents");
                Seed(db, sizes, Data.Small, Data.ToDocument);
                return LookupPhases.Build(db, db.GetCollection<SmallEntity>(ReadName), sizes);
            case "commit":
                Check.That(api is "mapped" or "one_sync" or "one_sync_lazy", "the commit set measures runtime-mapped small documents");
                CreateIndex(db, WriteName);
                return CommitPhases.Build(db, db.GetCollection<SmallEntity>(WriteName), db.GetCollection<HeavyEntity>("bulk"), sizes);
            case "fields":
                Check.That(api == "doc", "the fields set measures BsonDocument collections");
                return FieldPosition.Build(db, sizes);
            default: throw new ArgumentException("Unknown --set: " + set);
        }
    }

    private static IEnumerable<Scenario> Entity<T>(LiteDatabase db, string api, Sizes sizes, Func<int, Random, T> make,
        Func<T, BsonDocument> toDocument, TypedQueries<T> queries)
    {
        var values = Seed(db, sizes, make, toDocument).Select(queries.Value).ToArray();
        CreateIndex(db, WriteName);
        switch (api)
        {
            case "doc":
                return ReadScenarios.Build(Access<BsonDocument>.Documents(db.GetCollection(ReadName)), values, sizes)
                    .Concat(WriteScenarios.Build(db, Access<BsonDocument>.Documents(db.GetCollection(WriteName)),
                        (id, random) => toDocument(make(id, random)), sizes));
            case "mapped":
                return Typed(db.GetCollection<T>(ReadName), db.GetCollection<T>(WriteName));
#if DEV
            case "generated":
                return Typed(db.GetGeneratedCollection<T>(ReadName), db.GetGeneratedCollection<T>(WriteName));
#endif
            default: throw new ArgumentException("Unknown --api: " + api);
        }

        IEnumerable<Scenario> Typed(ILiteCollection<T> read, ILiteCollection<T> write) =>
            ReadScenarios.Build(Access<T>.Typed(read, queries), values, sizes)
                .Concat(WriteScenarios.Build(db, Access<T>.Typed(write, queries), make, sizes));
    }

    private static T[] Seed<T>(LiteDatabase db, Sizes sizes, Func<int, Random, T> make, Func<T, BsonDocument> toDocument)
    {
        var random = new Random(5021);
        var seed = Enumerable.Range(1, sizes.Seed).Select(id => make(id, random)).ToArray();
        CreateIndex(db, ReadName);
        // Every API reads the same stored documents, written once through the BsonDocument API.
        var documents = seed.Select(toDocument).ToArray();
        var collection = db.GetCollection(ReadName);
        Check.That(db.BeginTrans(), "begin seed");
        Check.That(collection.Insert(documents) == seed.Length, "seed count");
        Check.That(db.Commit(), "commit seed");
        db.Checkpoint();
        var stored = collection.FindAll().ToArray();
        Check.That(stored.Length == documents.Length, "stored count");
        for (var i = 0; i < stored.Length; i++)
            Check.That(LiteDB.JsonSerializer.Serialize(stored[i]) == LiteDB.JsonSerializer.Serialize(documents[i]), "stored contents");
        return seed;
    }

    private static void CreateIndex(LiteDatabase db, string collection)
    {
        db.GetCollection(collection).EnsureIndex("Key", BsonExpression.Create("$.Key"), true);
    }
}
