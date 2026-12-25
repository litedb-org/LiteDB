using LiteDB.Generated;

namespace LiteDB.Fuzz.Targets;

/// <summary>
/// Differential check of the mapper target: a [BsonSourceGenerated] entity stored through
/// GetGeneratedCollection must produce the same documents and objects as the runtime-mapped
/// GetCollection of the same entity on an equally configured mapper.
/// </summary>
internal static class GeneratedMappingCheck
{
    public static void Verify(FuzzContext context, bool enumAsInteger)
    {
        var random = context.Random;
        var serializeNulls = random.Next(2) == 0;
        var generated = new BsonMapper { EnumAsInteger = enumAsInteger, SerializeNullValues = serializeNulls };
        LiteDbGeneratedMappings.Register(generated);
        var runtime = new BsonMapper { EnumAsInteger = enumAsInteger, SerializeNullValues = serializeNulls };
        var rows = Enumerable.Range(1, random.Next(1, 9)).Select(id => Record(random, id)).ToList();

        using var generatedDb = new LiteDatabase(new MemoryStream(), generated);
        using var runtimeDb = new LiteDatabase(new MemoryStream(), runtime);
        var generatedRows = generatedDb.GetGeneratedCollection<GeneratedFuzzRecord>("generated");
        var runtimeRows = runtimeDb.GetCollection<GeneratedFuzzRecord>("runtime");
        context.Check(generatedRows.InsertBulk(rows) == rows.Count && runtimeRows.InsertBulk(rows) == rows.Count,
            "Generated or runtime-mapped bulk insert did not report every row.");

        var stored = generatedDb.GetCollection("generated").FindAll().ToDictionary(document => document["_id"].AsInt32);
        foreach (var row in rows)
        {
            var expected = runtime.ToDocument(row);
            context.Check(stored.TryGetValue(row.Id, out var document) && document.Equals(expected),
                $"Source-generated document for {row.Id} differed from the runtime mapper's document.");
            var decoded = generatedRows.FindById(row.Id);
            var reference = runtime.ToObject<GeneratedFuzzRecord>(expected);
            context.Check(decoded != null && decoded.Name == reference.Name && decoded.Score == reference.Score &&
                decoded.State == reference.State && decoded.Optional == reference.Optional &&
                decoded.Ratio.Equals(reference.Ratio) && decoded.Amount == reference.Amount,
                $"Source-generated object for {row.Id} differed from the runtime mapper's object.");
        }

        var threshold = random.NextInt64(-1000, 1000);
        context.Check(generatedRows.Count(record => record.Score > threshold) == rows.Count(record => record.Score > threshold),
            "Source-generated LINQ count differed from LINQ to objects.");
        context.Check(runtimeRows.Count(record => record.Score > threshold) == rows.Count(record => record.Score > threshold),
            "Runtime-mapped LINQ count differed from LINQ to objects.");
        VerifyCustomIdStorage(context, runtimeDb);
        context.Trace("mapper-generated", new { rows = rows.Count, serializeNulls, enumAsInteger });
    }

    // GetStorage<TFileId> maps file records with a scalar custom ID through the ordinary mapper.
    private static void VerifyCustomIdStorage(FuzzContext context, LiteDatabase db)
    {
        var storage = db.GetStorage<int>("generated_files", "generated_chunks");
        var id = context.Random.Next(1, 1000);
        var content = new byte[context.Random.Next(0, 600)];
        context.Random.NextBytes(content);
        storage.Upload(id, "f" + id + ".bin", new MemoryStream(content));
        var found = storage.FindById(id);
        using var read = new MemoryStream();
        found?.CopyTo(read);
        context.Check(found != null && found.Id == id && found.Length == content.Length && read.ToArray().SequenceEqual(content),
            "Custom-ID file storage did not read back the uploaded file.");
    }

    private static GeneratedFuzzRecord Record(Random random, int id) => new()
    {
        Id = id,
        Name = random.Next(5) switch { 0 => null, 1 => "", 2 => " padded ", _ => "g" + random.Next(1000) },
        Score = random.NextInt64(-1000, 1000),
        State = (GeneratedFuzzState)random.Next(3),
        Optional = random.Next(3) == 0 ? null : random.Next(-50, 50),
        Ratio = random.NextDouble() * 1000,
        Amount = random.Next(-5000, 5000) / 100m
    };
}

public enum GeneratedFuzzState { Idle, Busy, Done }

[BsonSourceGenerated]
public sealed class GeneratedFuzzRecord
{
    public int Id { get; set; }
    public string Name { get; set; }
    public long Score { get; set; }
    public GeneratedFuzzState State { get; set; }
    public int? Optional { get; set; }
    public double Ratio { get; set; }
    public decimal Amount { get; set; }
}
