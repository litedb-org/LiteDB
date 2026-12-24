using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using LiteDB.Engine;
using LiteDB.Generated;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>Nested entities and collections: generated mapping against the runtime mapper, in both directions.</summary>
[TestClass]
public sealed class NestedMappingTests
{
    private static readonly DateTimeOffset Time = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static NestedOrder.Line Line(int number) => new()
    {
        Sku = " sku " + number, Quantity = number, Price = number % 2 == 0 ? null : number / 4m, Tags = number % 3 == 0 ? null : ["", " x ", null],
        State = (GeneratedScalarState)(number % 3)
    };

    private static IEnumerable<NestedOrder> Orders()
    {
        yield return new NestedOrder { Id = 1 };
        yield return new NestedOrder { Id = 2, Home = new NestedAddress(), Work = null!, Lines = [], Array = [], ReadOnly = [], Places = [], Groups = [] };
        yield return new NestedOrder
        {
            Id = 3, Name = "full", Home = new NestedAddress { Id = 5, City = " Vienna ", Country = "AT", Note = "", Ignored = "not stored" },
            Lines = [Line(1), null!, Line(2), Line(3)], Array = [Line(4), null!], ReadOnly = [null, Line(5)],
            Places = new() { ["b"] = new NestedAddress { City = "B" }, ["a"] = null, ["_id"] = new NestedAddress { Id = 9 } },
            Groups = [[Line(6), Line(7)], null, [], [Line(8)]]
        };
        yield return new NestedOrder { Id = 4, ReadOnly = new List<NestedOrder.Line?> { Line(1) }.AsReadOnly(), Lines = Enumerable.Range(0, 60).Select(Line).ToList() };
    }

    private static IEnumerable<CollectionShapesRecord> Collections()
    {
        yield return new CollectionShapesRecord { Id = 1 };
        yield return new CollectionShapesRecord
        {
            Id = 2, Numbers = [], NumberArray = [], OptionalNumbers = [], Texts = [], Longs = [], Doubles = [], Keys = [], Set = [], NumberSet = new HashSet<int>(),
            States = [], OptionalStates = [], Times = [], Blobs = [], Bytes = [], Jagged = [], TextGroups = [], Counts = [],
            Labels = new Dictionary<string, string?>(), Series = [], Dynamic = [], Values = [], Vector = [], Vectors = []
        };
        yield return new CollectionShapesRecord
        {
            Id = 3, Numbers = [1, int.MinValue], NumberArray = [7, 0], OptionalNumbers = [1, null, 3], Texts = new[] { " a ", "", null, "é 世界" },
            Longs = new HashSet<long> { 5, long.MaxValue }, Doubles = Enumerable.Range(1, 3).Select(number => number / 2.0), Keys = [new Guid(1, 2, 3, new byte[8])],
            Set = ["x", " y "], NumberSet = new SortedSet<int> { 3, 1, 2 }, States = [GeneratedScalarState.Ready, GeneratedScalarState.Completed],
            OptionalStates = [null, GeneratedScalarState.Ready], Times = [Time, null], Blobs = [[1, 2], null, []], Bytes = [0, 255],
            Jagged = [[1, 2], [], null!, [3]], TextGroups = [["a", null], null, []], Counts = new() { ["z"] = 1, ["a"] = -1, ["_id"] = 3 },
            Labels = new SortedDictionary<string, string?> { ["b"] = " text ", ["a"] = null, ["c"] = "" }, Series = new() { ["one"] = [1, 2], ["none"] = null, ["empty"] = [] },
            Dynamic = [new() { ["n"] = 1, ["list"] = new object?[] { "x", null } }, null, []],
            Values = new() { ["b"] = 1, ["a"] = new Dictionary<string, object?> { ["x"] = "text", ["n"] = null } }, Vector = [1.5f, 0, -2], Vectors = [[0.1f], null, []]
        };
    }

    private static IEnumerable<NodeRecord> Nodes()
    {
        yield return new NodeRecord { Id = 1, Name = "leaf" };
        yield return new NodeRecord
        {
            Id = 2, Next = new NodeRecord { Id = 1, Next = new NodeRecord { Name = "end", Children = [] } },
            Children = [new NodeRecord { Id = 1, Children = [new NodeRecord { Id = 8, Name = "deep" }, new NodeRecord()] }, new NodeRecord { Id = 9 }]
        };
    }

    private static IEnumerable<AnnotatedOwnerRecord> Owners()
    {
        yield return new AnnotatedOwnerRecord { Id = 1 };
        yield return new AnnotatedOwnerRecord
        {
            Id = 2, Child = new AnnotatedChildRecord { Id = 3, Name = "child", BaseText = "base" }, Children = [new AnnotatedChildRecord { Name = "other" }],
            Other = new ChildWithIgnoredId { Id = 4, ChildWithIgnoredIdId = 5 }
        };
    }

    private static IEnumerable<BsonMapper> Mappers()
    {
        yield return new BsonMapper();
        yield return new BsonMapper { SerializeNullValues = true, EnumAsInteger = true };
        yield return new BsonMapper { TrimWhitespace = false, EmptyStringToNull = false, SerializeNullValues = true };
        yield return new BsonMapper { EmptyStringToNull = false };
    }

    [TestMethod]
    public void NestedEntities_AreStoredAndReadLikeByTheRuntimeMapper() => Compare(Orders);

    [TestMethod]
    public void Collections_AreStoredAndReadLikeByTheRuntimeMapper() => Compare(Collections);

    [TestMethod]
    public void SelfContainingEntities_AreStoredAndReadLikeByTheRuntimeMapper() => Compare(Nodes);

    [TestMethod]
    public void AnnotatedNestedEntities_AreStoredAndReadLikeByTheRuntimeMapper() => Compare(Owners);

    [TestMethod]
    public void PropertiesHiddenFromNeitherMapper_AreStoredAndReadLikeByTheRuntimeMapper()
    {
        Compare<PartlyHiddenRecord>(() => [new PartlyHiddenRecord { Id = 1 }, Fill(new PartlyHiddenRecord())]);
        Compare<PartlyHiddenOwnerRecord>(() => [new PartlyHiddenOwnerRecord { Id = 1 }, new PartlyHiddenOwnerRecord { Id = 2, Part = Fill(new PartlyHiddenPart()) }]);

        static T Fill<T>(T part) where T : PartlyHiddenBase
        {
            (part.Id, part.Text, part.Other, part.Number) = (2, "text", "other", 7);
            return part;
        }
    }

    internal static void Compare<T>(Func<IEnumerable<T>> create)
    {
        foreach (var storage in new[] { CompactStorageMode.Legacy, CompactStorageMode.Compact })
        {
            foreach (var (runtime, generated) in Mappers().Zip(Mappers()))
            {
                LiteDbGeneratedMappings.Register(generated);
                using var runtimeData = new MemoryStream();
                using var generatedData = new MemoryStream();
                using var runtimeDatabase = new LiteDatabase(CreateEngine(runtimeData, storage), runtime);
                using var generatedDatabase = new LiteDatabase(CreateEngine(generatedData, storage), generated);
                var expected = runtimeDatabase.GetCollection<T>("rows");
                var actual = generatedDatabase.GetGeneratedCollection<T>("rows");
                // Repeat them, so that compact storage learns their shapes.
                for (var round = 0; round < 12; round++)
                {
                    foreach (var (left, right) in create().Zip(create()))
                    {
                        SetId(left, round);
                        SetId(right, round);
                        expected.Insert(left);
                        actual.Insert(right);
                    }
                }

                // The text has the fields in stored order.
                var documents = runtimeDatabase.GetCollection("rows").FindAll().ToArray();
                CollectionAssert.AreEqual(documents.Select(document => document.ToString()).ToArray(),
                    generatedDatabase.GetCollection("rows").FindAll().Select(document => document.ToString()).ToArray());

                var entities = expected.FindAll().Select(NestedDescription.Of).ToArray();
                Assert.AreEqual(create().Count() * 12, entities.Length);
                CollectionAssert.AreEqual(entities, actual.FindAll().Select(NestedDescription.Of).ToArray(), "Generated read of generated documents.");
                CollectionAssert.AreEqual(entities, generatedDatabase.GetCollection<T>("rows").FindAll().Select(NestedDescription.Of).ToArray(), "Runtime read of generated documents.");

                runtimeDatabase.Checkpoint();
                foreach (var throughDocuments in new[] { false, true })
                {
                    using var reader = new LiteDatabase(CreateEngine(new MemoryStream(runtimeData.ToArray()), storage, throughDocuments), generated);
                    CollectionAssert.AreEqual(entities, reader.GetGeneratedCollection<T>("rows").FindAll().Select(NestedDescription.Of).ToArray(), "Generated read of runtime documents.");
                }
            }
        }
    }

    private static void SetId<T>(T entity, int round)
    {
        var property = typeof(T).GetProperty("Id")!;
        property.SetValue(entity, (int)property.GetValue(entity)! + round * 100);
    }

    private static LiteEngine CreateEngine(Stream data, CompactStorageMode storage, bool throughDocuments = false)
    {
        var settings = new EngineSettings { DataStream = data, LogStream = new MemoryStream(), CompactStorage = storage };
        // A read transform needs documents, so generated collections go through them.
        if (throughDocuments) settings.ReadTransform = static (_, value) => value;
        return new LiteEngine(settings);
    }
}
