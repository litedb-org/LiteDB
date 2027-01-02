using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using LiteDB.AotTests.Shapes;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static LiteDB.AotTests.SourceGeneratedMappingTestHelper;

namespace LiteDB.AotTests;

/// <summary>A generated collection writes, pages, and converts like the collection with runtime mapping.</summary>
[TestClass]
public sealed class GeneratedCollectionParityTests
{
    [DataTestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void SingleWriteWhoseIdCannotBeSet_StoresNothing(bool isGenerated, bool isUpsert)
    {
        using var database = new LiteDatabase(new MemoryStream(), CreateGeneratedMapper());
        Check<StringId>("text");
        Check<BytesId>("bytes");
        Check<EnumId>("enum");

        // The user code of a setter can fail too.
        var throwing = Collection<GeneratedScalarRecord>("throwing");
        throwing.EntityMapper.Id.Setter = static (_, _) => throw new InvalidOperationException("setter");
        Assert.AreEqual("setter", Assert.ThrowsException<InvalidOperationException>(() => Write(throwing, new GeneratedScalarRecord())).Message);
        Assert.AreEqual(0, database.GetCollection("throwing").Count());

        void Check<T>(string name) where T : class, new()
        {
            var collection = Collection<T>(name);
            if (typeof(T) == typeof(EnumId))
            {
                // Zero is a value of the enum and no missing ID.
                Write(collection, new T());
                Assert.AreEqual(1, database.GetCollection(name).Count());
                return;
            }

            var error = Assert.ThrowsException<LiteException>(() => Write(collection, new T()));
            Assert.AreEqual(LiteException.DATA_TYPE_NOT_ASSIGNABLE, error.ErrorCode);
            Assert.AreEqual(0, database.GetCollection(name).Count());
        }

        ILiteCollection<T> Collection<T>(string name) => isGenerated ? database.GetGeneratedCollection<T>(name) : database.GetCollection<T>(name);

        void Write<T>(ILiteCollection<T> collection, T entity)
        {
            if (isUpsert) collection.Upsert(entity);
            else collection.Insert(entity);
        }
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Find_DoesNotChangeTheQueryOfTheCaller(bool isGenerated)
    {
        using var database = new LiteDatabase(new MemoryStream(), CreateGeneratedMapper());
        var collection = isGenerated ? database.GetGeneratedCollection<GeneratedScalarRecord>("c") : database.GetCollection<GeneratedScalarRecord>("c");
        collection.Insert(Enumerable.Range(1, 5).Select(static id => new GeneratedScalarRecord { Id = id, Name = "a" }));

        var query = new Query { Offset = 1, Limit = 3 };
        query.Where.Add("_id > 0");
        query.OrderBy.Add(new QueryOrder("_id", Query.Descending));
        Assert.AreEqual(4, collection.FindOne(query).Id);
        CollectionAssert.AreEqual(new[] { 3, 2 }, collection.Find(query, 2, 2).Select(static record => record.Id).ToArray());
        CollectionAssert.AreEqual(new[] { 4, 3, 2 }, collection.Find(query).Select(static record => record.Id).ToArray());
        Assert.AreEqual((1, 3, 1, 1), (query.Offset, query.Limit, query.Where.Count, query.OrderBy.Count));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DictionaryKeysOfOneField_AreRefused(bool isGenerated)
    {
        var mapper = CreateGeneratedMapper();
        using var database = new LiteDatabase(new MemoryStream(), mapper);
        var collection = isGenerated ? database.GetGeneratedCollection<DynamicDictionaryRecord>("c") : database.GetCollection<DynamicDictionaryRecord>("c");
        var values = new Dictionary<string, object?> { ["key"] = 1, ["KEY"] = 2 };
        foreach (var fields in new[] { values, new Dictionary<string, object?> { ["list"] = new object[] { values } } })
        {
            var error = Assert.ThrowsException<LiteException>(() => collection.Insert(new DynamicDictionaryRecord { Id = 1, Fields = fields }));
            StringAssert.Contains(error.Message, "Dictionary keys serialize to the same BSON field name 'KEY'.");
        }

        Assert.AreEqual(0, collection.Count());

        // The same for a dictionary that an expression captures.
        var captured = Assert.ThrowsException<NotSupportedException>(() => collection.Count(record => record.Fields == values));
        StringAssert.Contains(captured.Message, "Dictionary keys serialize to the same BSON field name 'KEY'.");
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ScalarResults_ConvertLikeTheMembers(bool isGenerated)
    {
        using var database = new LiteDatabase(new MemoryStream(), CreateGeneratedMapper());
        var collection = isGenerated ? database.GetGeneratedCollection<EveryScalar>("c") : database.GetCollection<EveryScalar>("c");
        var enums = isGenerated ? database.GetGeneratedCollection<EveryEnum>("c") : database.GetCollection<EveryEnum>("c");
        var documents = database.GetCollection("c");
        documents.Insert(new BsonDocument { ["_id"] = 1, ["Byte"] = 300, ["UInt32"] = -1, ["Int32"] = 1.5, ["Int64"] = 2.5, ["Decimal"] = "x", ["Bytes"] = 1 });
        AssertRefused(() => collection.Query().Select(static record => record.Byte).ToList());
        AssertRefused(() => collection.Query().Select(static record => record.UInt32).ToList());
        AssertRefused(() => collection.Query().Select(static record => record.Int32).ToList());
        AssertRefused(() => collection.Query().Select(static record => record.Int64).ToList());
        AssertRefused(() => collection.Query().Select(static record => record.Decimal).ToList());
        AssertRefused(() => collection.Query().Select(static record => record.Bytes).ToList());
        AssertRefused(() => collection.Max(static record => record.Int32));
        AssertRefused(() => enums.Query().Select(static record => record.Byte).ToList());

        documents.Update(new BsonDocument { ["_id"] = 1, ["Byte"] = 1, ["UInt32"] = 5_000_000L, ["Int64"] = 7L });
        Assert.AreEqual((byte)1, collection.Query().Select(static record => record.Byte).Single());
        Assert.AreEqual(5_000_000u, collection.Query().Select(static record => record.UInt32).Single());
        Assert.AreEqual(7L, collection.Max(static record => record.Int64));
        Assert.AreEqual(ByteKind.One, enums.Query().Select(static record => record.Byte).Single());

        static void AssertRefused(Action action)
        {
            try
            {
                action();
            }
            catch (Exception error) when (error is not UnitTestAssertException)
            {
                return;
            }

            Assert.Fail("The stored value was changed.");
        }
    }
}
