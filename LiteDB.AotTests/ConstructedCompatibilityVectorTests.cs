using System;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static LiteDB.AotTests.NestedCompatibilityVectorTests;

namespace LiteDB.AotTests;

/// <summary>Fixed documents of entities that need a constructor or an init-only property, which neither mapper may change.</summary>
[TestClass]
public sealed class ConstructedCompatibilityVectorTests
{
    [TestMethod]
    public void PositionalRecord_MatchesGoldenAndCrossReads() => Execute(
        static () => new PositionalRecord(5, " name ", 1.5, ["a", null], new ConstructedPoint(1, 2, "b") { Path = [3] }, GeneratedScalarState.Ready)
        {
            Points = new() { ["p"] = new ConstructedPoint(4, 5, null) { Path = null } }
        },
        new BsonDocument
        {
            ["_id"] = 5, ["Name"] = "name", ["Score"] = 1.5, ["Tags"] = new BsonArray { "a", BsonValue.Null },
            ["Place"] = new BsonDocument { ["Y"] = 2L, ["text"] = "b", ["Sum"] = 3L, ["Path"] = new BsonArray { 3 }, ["X"] = 1 }, ["State"] = "Ready",
            ["Extra"] = "extra", ["Points"] = new BsonDocument { ["p"] = new BsonDocument { ["Y"] = 5L, ["Sum"] = 9L, ["X"] = 4 } }
        },
        record =>
        {
            Assert.AreEqual((1, 2L, "b"), (record.Place!.X, record.Place.Y, record.Place.Label));
            Assert.AreEqual(GeneratedScalarState.Ready, record.State);
            Assert.AreEqual(4, record.Points!["p"].X);
        });

    [TestMethod]
    public void InitOnlyAndRequiredMembers_MatchGoldenAndCrossRead() => Execute(
        static () => new InitialValuesRecord
        {
            Id = 6, Name = "a", Number = 7, Ignored = "ignored", Time = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), Numbers = [1, 2], Texts = [null, "b"],
            Part = new InitialValuesPart { Text = "c", Count = 0, Amount = 1.50m, Shared = 3 }
        }.Hide("d"),
        new BsonDocument
        {
            ["_id"] = 6, ["Name"] = "a", ["Number"] = 7, ["Time"] = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc), ["Numbers"] = new BsonArray { 1, 2 },
            ["Texts"] = new BsonArray { BsonValue.Null, "b" }, ["Hidden"] = "d",
            ["Part"] = new BsonDocument { ["Text"] = "c", ["Count"] = 0, ["Amount"] = 1.50m, ["BaseText"] = "base", ["Shared"] = 3L }
        },
        record =>
        {
            Assert.AreEqual(("a", 7, "d"), (record.Name, record.Number, record.Hidden));
            Assert.AreEqual((0, 1.50m, 3L), (record.Part!.Count, record.Part.Amount, record.Part.Shared));
        });

    [TestMethod]
    public void ImmutableType_MatchesGoldenAndCrossReads() => Execute(
        static () => new ImmutableRecord("name", 7, "key", 4, new ImmutablePart(1, [2, 3])),
        new BsonDocument
        {
            ["_id"] = 7, ["Name"] = "NAME", ["k"] = "key", ["Length"] = 4, ["Part"] = new BsonDocument { ["Number"] = 1, ["Items"] = new BsonArray { 2, 3 }, ["Stored"] = 2 }
        },
        record =>
        {
            Assert.AreEqual(("NAME", "key", 4), (record.Name, record.Key, record.Length));
            CollectionAssert.AreEqual(new[] { 2, 3 }, (System.Collections.ICollection)record.Part!.Items!);
        });
}
