using System;
using System.Linq;

using LiteDB.Generated;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>Fixed documents of nested entities and collections, which neither mapper may change.</summary>
[TestClass]
public sealed class NestedCompatibilityVectorTests
{
    [TestMethod]
    public void NestedEntities_MatchGoldenAndCrossRead() => Execute(
        static () => new NestedOrder
        {
            Id = 5, Name = "order", Home = new NestedAddress { Id = 7, City = "Vienna", Country = "AT", Note = "", Ignored = "not stored" }, Work = null!,
            Lines = [new() { Sku = " a ", Quantity = 2, Price = 1.50m, Tags = ["x", null, ""], State = GeneratedScalarState.Completed }, null!], Array = [], ReadOnly = [new()],
            Places = new() { ["first"] = new NestedAddress { City = "Graz" }, ["none"] = null }, Groups = [[new() { Quantity = 3 }], null, []]
        },
        new BsonDocument
        {
            ["_id"] = 5, ["Name"] = "order",
            ["Home"] = new BsonDocument { ["_id"] = 7, ["town"] = "Vienna", ["Label"] = "Vienna/AT", ["Note"] = BsonValue.Null, ["Fixed"] = new BsonArray { 1 }, ["Country"] = "AT" },
            ["Lines"] = new BsonArray
            {
                new BsonDocument { ["Sku"] = "a", ["Quantity"] = 2, ["Price"] = 1.50m, ["Tags"] = new BsonArray { "x", BsonValue.Null, BsonValue.Null }, ["State"] = "Completed" },
                BsonValue.Null
            },
            ["Array"] = new BsonArray(), ["ReadOnly"] = new BsonArray { new BsonDocument { ["Quantity"] = 0, ["State"] = "0" } },
            ["Places"] = new BsonDocument
            {
                ["first"] = new BsonDocument { ["_id"] = 0, ["town"] = "Graz", ["Label"] = "Graz/", ["Fixed"] = new BsonArray { 1 } },
                ["none"] = BsonValue.Null
            },
            ["Groups"] = new BsonArray { new BsonArray { new BsonDocument { ["Quantity"] = 3, ["State"] = "0" } }, BsonValue.Null, new BsonArray() }
        },
        order =>
        {
            Assert.AreEqual("a", order.Lines![0].Sku);
            Assert.IsNull(order.Lines[1]);
            CollectionAssert.AreEqual(new string?[] { "x", null, null }, order.Lines[0].Tags);
            Assert.AreEqual("initial", order.Work.City, "A member that is not stored keeps its initial value.");
            Assert.IsNull(order.Home!.Note);
            Assert.AreEqual("Graz", order.Places!["first"]!.City);
            Assert.AreEqual(3, order.Groups![0]![0].Quantity);
        });

    [TestMethod]
    public void Collections_MatchGoldenAndCrossRead() => Execute(
        static () => new CollectionShapesRecord
        {
            Id = 6, Numbers = [1, -2], NumberArray = [], OptionalNumbers = [null, 4], Texts = ["a", null], Longs = [long.MaxValue], Doubles = [0.5], Keys = [new Guid(1, 2, 3, new byte[8])],
            Set = ["one"], NumberSet = null, States = [GeneratedScalarState.Ready], OptionalStates = [null], Blobs = [[1], null], Bytes = [255], Jagged = [[1, 2], null!],
            TextGroups = [["b"]], Counts = new() { ["x"] = 1 }, Labels = null, Series = new() { ["s"] = [1, 2] }, Dynamic = [new() { ["n"] = 1L }]
        },
        new BsonDocument
        {
            ["_id"] = 6, ["Numbers"] = new BsonArray { 1, -2 }, ["NumberArray"] = new BsonArray(), ["OptionalNumbers"] = new BsonArray { BsonValue.Null, 4 },
            ["Texts"] = new BsonArray { "a", BsonValue.Null }, ["Longs"] = new BsonArray { long.MaxValue }, ["Doubles"] = new BsonArray { 0.5 },
            ["Keys"] = new BsonArray { new Guid(1, 2, 3, new byte[8]) }, ["Set"] = new BsonArray { "one" }, ["States"] = new BsonArray { "Ready" },
            ["OptionalStates"] = new BsonArray { BsonValue.Null }, ["Blobs"] = new BsonArray { new byte[] { 1 }, BsonValue.Null }, ["Bytes"] = new BsonArray { 255 },
            ["Jagged"] = new BsonArray { new BsonArray { 1, 2 }, BsonValue.Null }, ["TextGroups"] = new BsonArray { new BsonArray { "b" } },
            ["Counts"] = new BsonDocument { ["x"] = 1 }, ["Series"] = new BsonDocument { ["s"] = new BsonArray { 1, 2 } },
            ["Dynamic"] = new BsonArray { new BsonDocument { ["n"] = 1L } }
        },
        record =>
        {
            CollectionAssert.AreEqual(new[] { 1, -2 }, record.Numbers);
            CollectionAssert.AreEqual(new byte[] { 255 }, record.Bytes);
            Assert.IsNull(record.NumberSet);
            Assert.AreEqual(1L, record.Dynamic!.Single()!["n"]);
        });

    [TestMethod]
    public void SelfContainingEntities_MatchGoldenAndCrossRead() => Execute(
        static () => new NodeRecord { Id = 8, Name = "root", Next = new() { Id = 1, Next = new() { Id = 2 } }, Children = [new() { Id = 3, Children = [new() { Id = 4 }] }] },
        new BsonDocument
        {
            ["_id"] = 8, ["Name"] = "root", ["Next"] = new BsonDocument { ["_id"] = 1, ["Next"] = new BsonDocument { ["_id"] = 2 } },
            ["Children"] = new BsonArray { new BsonDocument { ["_id"] = 3, ["Children"] = new BsonArray { new BsonDocument { ["_id"] = 4 } } } }
        },
        node =>
        {
            Assert.AreEqual(2, node.Next!.Next!.Id);
            Assert.AreEqual(4, node.Children![0].Children![0].Id);
        });

    internal static void Execute<T>(Func<T> create, BsonDocument golden, Action<T> verifyStored)
    {
        // The first check sees the entity that was inserted, which still has what is not stored.
        var expected = NestedDescription.Of(new BsonMapper().ToObject<T>(golden));
        void Verify(T entity, BsonValue id)
        {
            Assert.AreEqual(golden["_id"], id);
            if (NestedDescription.Of(entity) == NestedDescription.Of(create())) return;
            Assert.AreEqual(expected, NestedDescription.Of(entity));
            verifyStored(entity);
        }

        verifyStored(new BsonMapper().ToObject<T>(golden));
        new BsonCompatibilityVector<T, T>
        {
            CreateOrdinary = create,
            CreateGenerated = create,
            CreateOrdinaryMapper = static () => new BsonMapper(),
            CreateGeneratedMapper = static () =>
            {
                var mapper = new ThrowingConversionMapper();
                LiteDbGeneratedMappings.Register(mapper);
                return mapper;
            },
            Golden = golden,
            IsStoredCompactly = true,
            VerifyOrdinary = Verify,
            VerifyGenerated = Verify
        }.Execute();
    }
}
