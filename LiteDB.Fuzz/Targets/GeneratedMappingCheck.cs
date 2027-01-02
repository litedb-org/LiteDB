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
            var reference = runtimeRows.FindById(row.Id);
            context.Check(decoded != null && reference != null && decoded.Name == reference.Name && decoded.Score == reference.Score &&
                decoded.State == reference.State && decoded.Optional == reference.Optional &&
                decoded.HasSameDetails(reference),
                $"Source-generated object for {row.Id} differed from the runtime mapper's object.");
        }

        // Both ways to store an enum are read, whichever the mapper writes.
        var changed = stored[rows[0].Id];
        foreach (var state in new BsonValue[] { (int)rows[0].State, rows[0].State.ToString() })
        {
            changed["State"] = state;
            generatedDb.GetCollection("generated").Update(changed);
            context.Check(generatedRows.FindById(rows[0].Id).State == rows[0].State, $"Source-generated mapping did not read the enum value {state}.");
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

    private static GeneratedFuzzRecord Record(Random random, int id)
    {
        var record = new GeneratedFuzzRecord
        {
            Id = id,
            Name = random.Next(5) switch { 0 => null, 1 => "", 2 => " padded ", _ => "g" + random.Next(1000) },
            Score = random.NextInt64(-1000, 1000),
            State = (GeneratedFuzzState)random.Next(3),
            Optional = random.Next(3) == 0 ? null : random.Next(-50, 50)
        };
        // Derived values, so that recorded inputs of this target keep their meaning.
        record.SetDetails(new Random(DetailSeed(record)));
        return record;
    }

    /// <summary>A record derived from an id and a value alone, for targets that keep their own model.</summary>
    internal static GeneratedFuzzRecord Record(int id, int value)
    {
        var record = new GeneratedFuzzRecord { Id = id, Name = "g" + value, Score = value, State = (GeneratedFuzzState)(value % 3), Optional = value % 2 == 0 ? null : value };
        record.SetDetails(new Random(DetailSeed(record)));
        return record;
    }

    private static int DetailSeed(GeneratedFuzzRecord record) => unchecked((int)(record.Score * 397) ^ record.Id);
}

public enum GeneratedFuzzState { Idle, Busy, Done }

/// <summary>A nested entity that can hold others of its own type.</summary>
public sealed class GeneratedFuzzPart
{
    public string Label { get; set; }
    public int? Size { get; set; }
    public GeneratedFuzzState State { get; set; }
    public GeneratedFuzzPart Inner { get; set; }
    public GeneratedFuzzPart[] Others { get; set; }

    internal static GeneratedFuzzPart Create(Random random, int depth) => random.Next(5) == 0 ? null : new GeneratedFuzzPart
    {
        Label = random.Next(4) switch { 0 => null, 1 => " ", _ => "part " + random.Next(100) },
        Size = random.Next(3) == 0 ? null : random.Next(),
        State = (GeneratedFuzzState)random.Next(3),
        Inner = depth == 0 ? null : Create(random, depth - 1),
        Others = depth == 0 || random.Next(3) == 0 ? null : Enumerable.Range(0, random.Next(4)).Select(_ => Create(random, depth - 1)).ToArray()
    };

    internal static string Describe(GeneratedFuzzPart part) => part == null ? "null" :
        $"({part.Label ?? "null"},{part.Size},{part.State},{Describe(part.Inner)},{Describe(part.Others)})";

    internal static string Describe(IEnumerable<GeneratedFuzzPart> parts) => parts == null ? "null" : "[" + string.Join(";", parts.Select(Describe)) + "]";
}

/// <summary>A nested entity that only its constructor and init-only members can fill.</summary>
public record GeneratedFuzzPoint(int X, string Label, GeneratedFuzzState? State, GeneratedFuzzPoint Next)
{
    public double? Weight { get; init; } = 1;
    public required long Offset { get; init; }

    internal static GeneratedFuzzPoint Create(Random random, int depth) => random.Next(5) == 0 ? null : new GeneratedFuzzPoint(
        random.Next(), random.Next(4) switch { 0 => null, 1 => "", _ => "point " + random.Next(100) },
        random.Next(3) == 0 ? null : (GeneratedFuzzState)random.Next(3), depth == 0 ? null : Create(random, depth - 1))
    {
        Weight = random.Next(3) == 0 ? null : random.NextDouble(),
        Offset = random.NextInt64()
    };
}

[BsonSourceGenerated]
public sealed class GeneratedFuzzRecord
{
    public int Id { get; set; }
    public string Name { get; set; }
    public long Score { get; set; }
    public GeneratedFuzzState State { get; set; }
    public int? Optional { get; set; }
    public bool Flag { get; set; }
    public double Ratio { get; set; }
    public decimal Price { get; set; }
    public DateTime Created { get; set; }
    public Guid Key { get; set; }
    public ObjectId Reference { get; set; }
    public byte[] Payload { get; set; }
    public List<string> Tags { get; set; }
    public string[] Lines { get; set; }
    public Dictionary<string, object> Extra { get; set; }
    public GeneratedFuzzPart Part { get; set; }
    public List<GeneratedFuzzPart> Parts { get; set; }
    public Dictionary<string, GeneratedFuzzPart> Named { get; set; }
    public List<int?> Numbers { get; set; }
    public double[][] Groups { get; set; }
    public float[] Weights { get; set; }
    public GeneratedFuzzPoint Point { get; private set; }
    public List<GeneratedFuzzPoint> Points { get; private set; }

    internal void SetDetails(Random random)
    {
        var bytes = new byte[16];
        random.NextBytes(bytes);
        Flag = random.Next(2) == 0;
        Ratio = random.NextDouble() * 1000 - 500;
        Price = random.Next(-100000, 100000) / 100m;
        Created = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(random.Next());
        Key = new Guid(bytes);
        Reference = new ObjectId(random.Next(), random.Next(1 << 23), (short)random.Next(short.MaxValue), random.Next(1 << 23));
        Payload = random.Next(4) == 0 ? null : bytes[..random.Next(17)];
        Tags = random.Next(4) == 0 ? null : Enumerable.Range(0, random.Next(4)).Select(n => "t" + n).ToList();
        Lines = random.Next(4) == 0 ? null : Enumerable.Range(0, random.Next(4)).Select(n => "l" + n).ToArray();
        Extra = random.Next(4) == 0 ? null : new Dictionary<string, object> { ["n"] = random.Next(), ["s"] = "x" };
        // Later additions come last: the values above belong to recorded inputs.
        Part = GeneratedFuzzPart.Create(random, 3);
        Parts = random.Next(4) == 0 ? null : Enumerable.Range(0, random.Next(5)).Select(_ => GeneratedFuzzPart.Create(random, 1)).ToList();
        Named = random.Next(4) == 0 ? null : Enumerable.Range(0, random.Next(4)).ToDictionary(n => "k" + n, _ => GeneratedFuzzPart.Create(random, 1));
        Numbers = random.Next(4) == 0 ? null : Enumerable.Range(0, random.Next(4)).Select(_ => random.Next(3) == 0 ? (int?)null : random.Next()).ToList();
        Groups = random.Next(4) == 0 ? null : Enumerable.Range(0, random.Next(4)).Select(n => random.Next(4) == 0 ? null : new double[n]).ToArray();
        Weights = random.Next(4) == 0 ? null : Enumerable.Range(0, random.Next(4)).Select(_ => random.Next(-1000, 1000) / 8f).ToArray();
        Point = GeneratedFuzzPoint.Create(random, 3);
        Points = random.Next(4) == 0 ? null : Enumerable.Range(0, random.Next(4)).Select(_ => GeneratedFuzzPoint.Create(random, 1)).ToList();
    }

    internal bool HasSameDetails(GeneratedFuzzRecord other) =>
        Flag == other.Flag && Ratio.Equals(other.Ratio) && Price == other.Price && Created == other.Created &&
        Created.Kind == other.Created.Kind && Key == other.Key && Reference == other.Reference &&
        Same(Payload, other.Payload) && Same(Tags, other.Tags) && Same(Lines, other.Lines) &&
        Same(Extra?.OrderBy(pair => pair.Key, StringComparer.Ordinal), other.Extra?.OrderBy(pair => pair.Key, StringComparer.Ordinal)) &&
        DescribeNested() == other.DescribeNested();

    private string DescribeNested() => string.Join("|", GeneratedFuzzPart.Describe(Part), GeneratedFuzzPart.Describe(Parts),
        Named == null ? "null" : string.Join(";", Named.Select(pair => pair.Key + GeneratedFuzzPart.Describe(pair.Value))),
        Numbers == null ? "null" : "[" + string.Join(";", Numbers.Select(number => number?.ToString() ?? "null")) + "]",
        Groups == null ? "null" : "[" + string.Join(";", Groups.Select(group => group == null ? "null" : string.Join(",", group) + ".")) + "]",
        Weights == null ? "null" : "[" + string.Join(";", Weights) + "]",
        Point, Points == null ? "null" : "[" + string.Join(";", Points) + "]");

    private static bool Same<T>(IEnumerable<T> left, IEnumerable<T> right) =>
        left == null || right == null ? left == null && right == null : left.SequenceEqual(right);
}
