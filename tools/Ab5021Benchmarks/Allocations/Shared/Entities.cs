using LiteDB;

namespace AllocationReport;

// The three entity shapes. Each stays inside the generator's supported subset (sealed, top level,
// parameterless constructor, read/write properties) so the runtime-mapped and generated paths
// store the same documents. Field names equal property names; Id maps to _id.

#if DEV
[BsonSourceGenerated]
#endif
public sealed class SmallEntity
{
    public int Id { get; set; }
    public int Key { get; set; }
    public int Value { get; set; }
    public string Payload { get; set; } = "";
}

public enum EntityStatus
{
    Draft,
    Active,
    Archived
}

#if DEV
[BsonSourceGenerated]
#endif
public sealed class MediumEntity
{
    public int Id { get; set; }
    public int Key { get; set; }
    public int Value { get; set; }
    public long Counter { get; set; }
    public double Score { get; set; }
    public decimal Price { get; set; }
    public bool Active { get; set; }
    public DateTime Created { get; set; }
    public Guid Reference { get; set; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string City { get; set; } = "";
    public EntityStatus Status { get; set; }
    public int? Optional { get; set; }
}

#if DEV
[BsonSourceGenerated]
#endif
public sealed class HeavyEntity
{
    public int Id { get; set; }
    public int Key { get; set; }
    public int Value { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public string[] Lines { get; set; } = Array.Empty<string>();
    public Dictionary<string, object> Attributes { get; set; } = new();
}

/// <summary>Deterministic entity and document factories. Run outside every measured region.</summary>
internal static class Data
{
    public static string Hex(Random random, int bytes)
    {
        var buffer = new byte[bytes];
        random.NextBytes(buffer);
        return Convert.ToHexString(buffer);
    }

    public static SmallEntity Small(int id, Random random) => new()
    {
        Id = id, Key = id * 17, Value = random.Next(1000), Payload = Hex(random, 48)
    };

    public static MediumEntity Medium(int id, Random random) => new()
    {
        Id = id, Key = id * 17, Value = random.Next(1000), Counter = id * 1_000_003L, Score = random.NextDouble() * 100,
        Price = random.Next(100_000) / 100m, Active = (id & 1) == 0,
        Created = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(id),
        Reference = new Guid(id, 7, 9, 1, 2, 3, 4, 5, 6, 7, 8), Name = "Name " + Hex(random, 8),
        Email = "user" + id + "@example.com", City = "City" + (id % 97), Status = (EntityStatus)(id % 3),
        Optional = id % 5 == 0 ? null : id
    };

    public static HeavyEntity Heavy(int id, Random random) => new()
    {
        Id = id, Key = id * 17, Value = random.Next(1000), Title = Hex(random, 32), Body = Hex(random, 500),
        Tags = Enumerable.Range(0, 8).Select(i => "tag-" + (id + i) % 50).ToList(),
        Lines = Enumerable.Range(0, 6).Select(_ => Hex(random, 20)).ToArray(),
        Attributes = new Dictionary<string, object>
        {
            ["owner"] = "owner-" + (id % 13), ["rank"] = id % 100, ["weight"] = id / 7.0, ["visible"] = (id & 1) == 1,
            ["origin"] = new Dictionary<string, object> { ["region"] = "eu-" + (id % 4), ["zone"] = id % 9 }
        }
    };

    public static BsonDocument ToDocument(SmallEntity e) => new()
    {
        ["_id"] = e.Id, ["Key"] = e.Key, ["Value"] = e.Value, ["Payload"] = e.Payload
    };

    public static BsonDocument ToDocument(MediumEntity e)
    {
        var doc = new BsonDocument
        {
            ["_id"] = e.Id, ["Key"] = e.Key, ["Value"] = e.Value, ["Counter"] = e.Counter, ["Score"] = e.Score,
            ["Price"] = e.Price, ["Active"] = e.Active, ["Created"] = e.Created, ["Reference"] = e.Reference,
            ["Name"] = e.Name, ["Email"] = e.Email, ["City"] = e.City, ["Status"] = e.Status.ToString()
        };
        if (e.Optional.HasValue) doc["Optional"] = e.Optional.Value;
        return doc;
    }

    public static BsonDocument ToDocument(HeavyEntity e)
    {
        var attributes = new BsonDocument();
        foreach (var pair in e.Attributes)
        {
            attributes[pair.Key] = pair.Value switch
            {
                string s => s, int i => i, double d => d, bool b => b,
                Dictionary<string, object> nested => new BsonDocument(nested.ToDictionary(x => x.Key,
                    x => x.Value is int n ? new BsonValue(n) : new BsonValue((string)x.Value))),
                _ => throw new InvalidOperationException("unexpected attribute")
            };
        }
        return new BsonDocument
        {
            ["_id"] = e.Id, ["Key"] = e.Key, ["Value"] = e.Value, ["Title"] = e.Title, ["Body"] = e.Body,
            ["Tags"] = new BsonArray(e.Tags.Select(t => new BsonValue(t))),
            ["Lines"] = new BsonArray(e.Lines.Select(t => new BsonValue(t))), ["Attributes"] = attributes
        };
    }
}
