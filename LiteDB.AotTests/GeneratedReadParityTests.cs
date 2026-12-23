using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

using LiteDB.Engine;
using LiteDB.Generated;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>
/// The two read methods the generator emits must agree: for every supported member type and every stored type they
/// give the same entity, or fail with the same exception.
/// </summary>
[TestClass]
public sealed class GeneratedReadParityTests
{
    private static IEnumerable<BsonValue> StoredValues() =>
    [
        BsonValue.Null, 0, 7, -1, 300, int.MaxValue, 5L, long.MaxValue, long.MinValue, 2.5, double.NaN, 1e300, 3.75m, decimal.MaxValue,
        "", "text", "Ready", "Captured", "BeyondInt32", "7", "true", "é 世界", true, false,
        new DateTime(2026, 3, 29, 1, 30, 0, DateTimeKind.Utc), DateTime.MinValue, DateTime.MaxValue,
        new Guid("00112233-4455-6677-8899-aabbccddeeff"), new ObjectId("0102030405060708090a0b0c"), Array.Empty<byte>(), new byte[] { 1, 2 },
        new BsonArray(), new BsonArray { "a", BsonValue.Null, "" }, new BsonArray { "a", 5 }, new BsonArray { new BsonArray { "x" }, new BsonDocument() },
        new BsonDocument(), new BsonDocument { ["a"] = new BsonArray { 1, BsonValue.Null, new BsonDocument { ["b"] = "c" } }, ["d"] = 2.5m },
        BsonValue.MinValue, BsonValue.MaxValue
    ];

    [TestMethod]
    public void EveryModel_ReadsStoredValuesLikeDocuments()
    {
        Compare(new ScalarCompatibilityRecord { Character = 'c' });
        Compare(new NativeScalarRecord { Character = 'c' });
        Compare(new NullableScalarBoundaryRecord());
        Compare(new NullableScalarRecord());
        Compare(new WideEnumRecord());
        Compare(new DateTimeOffsetRecord());
        Compare(new DynamicDictionaryRecord());
        Compare(new NullableListRecord());
        Compare(new StringArrayRecord());
        Compare(new AttributedScalarRecord());
        Compare(new HierarchyExecutionRecord());
        Compare(new SingleLevelExecutionRecord());
        Compare(new NullableGuidIdRecord());
        Compare(new CollectionShapesRecord());
        Compare(new NestedOrder
        {
            Home = new NestedAddress(), Lines = [new NestedOrder.Line()], Array = [new NestedOrder.Line()], Places = new() { ["a"] = new NestedAddress() },
            Groups = [[new NestedOrder.Line()]]
        });
        Compare(new NodeRecord { Next = new NodeRecord { Next = new NodeRecord() }, Children = [new NodeRecord { Children = [] }] });
    }

    private static void Compare<T>(T sample)
    {
        var mapper = new BsonMapper { SerializeNullValues = true };
        LiteDbGeneratedMappings.Register(mapper);
        using var data = new MemoryStream();
        BsonDocument template;
        using (var database = new LiteDatabase(data, mapper))
        {
            database.GetGeneratedCollection<T>("template").Upsert(sample);
            template = database.GetCollection("template").FindAll().Single();
        }

        foreach (var storage in new[] { CompactStorageMode.Legacy, CompactStorageMode.Compact })
        {
            var documents = new List<BsonDocument> { new() { ["_id"] = 1 } };
            foreach (var field in template.Keys.Where(name => name != "_id"))
            {
                foreach (var value in StoredValues().Concat(Vary(template[field])))
                {
                    var document = new BsonDocument { ["Unmapped"] = value, ["_id"] = documents.Count + 1 };
                    foreach (var name in template.Keys.Reverse().Where(name => name != "_id")) document[name] = name == field ? value : template[name];
                    documents.Add(document);
                }
            }

            var direct = Read<T>(storage, documents, throughDocuments: false);
            var expected = Read<T>(storage, documents, throughDocuments: true);
            for (var i = 0; i < documents.Count; i++)
                Assert.AreEqual(expected[i], direct[i], $"{typeof(T).Name}, {storage}: {documents[i]}");
        }
    }

    /// <summary>The value with each field of each document in it replaced, repeated under another case or missing.</summary>
    private static IEnumerable<BsonValue> Vary(BsonValue value)
    {
        if (value is BsonDocument document)
        {
            foreach (var name in document.Keys.Append("_type"))
            {
                foreach (var other in StoredValues().Concat(document.TryGetValue(name, out var current) ? Vary(current) : []))
                    yield return new BsonDocument(document) { ["Unmapped"] = other, [name] = other };
                var without = new BsonDocument(document);
                without.Remove(name);
                yield return without;
            }

            yield return new BsonDocument(document.Reverse().ToDictionary(pair => pair.Key.ToUpperInvariant(), pair => pair.Value));
        }
        else if (value is BsonArray array)
        {
            foreach (var other in StoredValues().Concat(array.SelectMany(Vary)))
                yield return new BsonArray(array.Append(other).Append(array.FirstOrDefault() ?? BsonValue.Null));
        }
    }

    private static string[] Read<T>(CompactStorageMode storage, List<BsonDocument> documents, bool throughDocuments)
    {
        var settings = new EngineSettings { DataStream = new MemoryStream(), CompactStorage = storage };
        // A read transform needs documents, so generated collections go through them.
        if (throughDocuments) settings.ReadTransform = static (_, value) => value;
        var mapper = new ThrowingConversionMapper();
        LiteDbGeneratedMappings.Register(mapper);
        var engine = new LiteEngine(settings);
        engine.Insert("records", documents, BsonAutoId.Int32);
        using var database = new LiteDatabase(engine, mapper);
        var records = database.GetGeneratedCollection<T>("records");
        return documents.Select(document =>
        {
            try { return NestedDescription.Of(records.FindById(document["_id"])); }
            catch (Exception ex) { return ex.GetType().FullName + ": " + ex.Message; }
        }).ToArray();
    }

    internal static string Describe<T>(T entity) => string.Join("; ", typeof(T).GetProperties()
        .Where(property => property.CanRead && property.CanWrite && property.GetIndexParameters().Length == 0)
        .Select(property => property.Name + "=" + DescribeValue(property.GetValue(entity))));

    internal static string DescribeValue(object? value) => value switch
    {
        null => "null",
        string text => "'" + text + "'",
        byte[] bytes => Convert.ToHexString(bytes),
        double number => BitConverter.DoubleToInt64Bits(number).ToString("X", CultureInfo.InvariantCulture),
        float number => BitConverter.SingleToInt32Bits(number).ToString("X", CultureInfo.InvariantCulture),
        decimal number => string.Join(",", decimal.GetBits(number)),
        DateTime time => time.Ticks + "/" + time.ToUniversalTime().Ticks,
        DateTimeOffset time => time.Ticks + "+" + time.Offset,
        IDictionary map => "{" + string.Join(",", map.Keys.Cast<object>().Select(key => key + ":" + DescribeValue(map[key]))) + "}",
        IEnumerable items => value.GetType().Name + "[" + string.Join(",", items.Cast<object?>().Select(DescribeValue)) + "]",
        _ => value.GetType().Name + " " + value
    };

    [TestMethod]
    public void Query_ReadsStoredValuesWithoutADocument()
    {
        var mapper = SourceGeneratedMappingTestHelper.CreateGeneratedMapper();
        using var database = new LiteDatabase(new MemoryStream(), mapper);
        var records = database.GetGeneratedCollection<ReadMethodRecord>("records");
        records.Insert(new ReadMethodRecord { Id = 1, Probe = 5 });

        StringAssert.StartsWith(records.FindById(1).ReadBy, "ReadExecution");
        StringAssert.StartsWith(records.FindAll().Single().ReadBy, "ReadExecution");
        StringAssert.StartsWith(records.Find(record => record.Probe == 5).Single().ReadBy, "ReadExecution");
        StringAssert.StartsWith(records.Find("ABS(Probe) = 5").Single().ReadBy, "DeserializeExecution", "This filter needs the document.");
    }
}

[BsonSourceGenerated]
public sealed class ReadMethodRecord
{
    private int _probe;

    public int Id { get; set; }

    /// <summary>The generated method that set <see cref="Probe"/> last.</summary>
    [BsonIgnore]
    public string ReadBy { get; private set; } = string.Empty;

    public int Probe
    {
        get => _probe;
        [MethodImpl(MethodImplOptions.NoInlining)]
        set
        {
            _probe = value;
            ReadBy = new StackFrame(1).GetMethod()?.Name ?? string.Empty;
        }
    }
}
