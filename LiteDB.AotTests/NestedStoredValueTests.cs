using System;
using System.IO;
using System.Linq;

using LiteDB.Engine;
using LiteDB.Generated;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>Stored values of another kind than the one generated mapping writes for a collection.</summary>
[TestClass]
public sealed class NestedStoredValueTests
{
    private static LiteDatabase Open(bool throughDocuments)
    {
        var mapper = new BsonMapper();
        LiteDbGeneratedMappings.Register(mapper);
        var settings = new EngineSettings { DataStream = new MemoryStream() };
        if (throughDocuments) settings.ReadTransform = static (_, value) => value;
        return new LiteDatabase(new LiteEngine(settings), mapper);
    }

    [TestMethod]
    public void StoredArray_WhereADictionaryIsDeclared_IsNamedInTheError()
    {
        foreach (var throughDocuments in new[] { false, true })
        {
            using var database = Open(throughDocuments: throughDocuments);
            var raw = database.GetCollection("rows");
            raw.Insert(new BsonDocument { ["_id"] = 1, ["Values"] = new BsonArray { 1 } });
            raw.Insert(new BsonDocument { ["_id"] = 2, ["Dynamic"] = new BsonArray { new BsonArray { 1 } } });
            raw.Insert(new BsonDocument { ["_id"] = 3, ["Counts"] = new BsonArray { 1 } });
            for (var id = 1; id <= 3; id++)
            {
                var error = Assert.ThrowsException<InvalidCastException>(() => database.GetGeneratedCollection<CollectionShapesRecord>("rows").FindById(id));
                Assert.AreEqual("A stored Array cannot be read as a document.", error.Message);
            }
        }
    }

    /// <summary>A float[] is stored as an array, but the member can also hold a vector.</summary>
    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void StoredVectorOrArray_IsReadAsSingleArray(bool throughDocuments)
    {
        using var database = Open(throughDocuments: throughDocuments);
        var raw = database.GetCollection("rows");
        var vector = new BsonVector([1.5f, -2]);
        raw.Insert(new BsonDocument { ["_id"] = 1, ["Vector"] = vector, ["Vectors"] = new BsonArray { vector, BsonValue.Null, new BsonArray { 1 } } });
        raw.Insert(new BsonDocument { ["_id"] = 2, ["Vector"] = new BsonArray { 1, 2L, 0.1, 3.5m, BsonValue.Null } });
        raw.Insert(new BsonDocument { ["_id"] = 3, ["Vector"] = new BsonArray() });
        raw.Insert(new BsonDocument { ["_id"] = 4 });
        var runtime = database.GetCollection<CollectionShapesRecord>("rows");
        var generated = database.GetGeneratedCollection<CollectionShapesRecord>("rows");
        for (var id = 1; id <= 4; id++)
        {
            Assert.AreEqual(NestedDescription.Of(runtime.FindById(id)), NestedDescription.Of(generated.FindById(id)));
            var expected = runtime.Query().Where(row => row.Id == id).Select(row => row.Vector).Single();
            CollectionAssert.AreEqual(expected, generated.Query().Where(row => row.Id == id).Select(row => row.Vector).Single());
            CollectionAssert.AreEqual(expected, generated.FindById(id).Vector);
        }

        CollectionAssert.AreEqual(new[] { 1, 2, 0.1f, 3.5f, 0 }, generated.FindById(2).Vector);
        raw.Insert(new BsonDocument { ["_id"] = 5, ["Vector"] = "text" });
        raw.Insert(new BsonDocument { ["_id"] = 6, ["Vector"] = new BsonArray { "text" } });
        Assert.AreEqual("A stored String cannot be read as an array.", Assert.ThrowsException<InvalidCastException>(() => generated.FindById(5)).Message);
        Assert.ThrowsException<FormatException>(() => generated.FindById(6));
    }
}
