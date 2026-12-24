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
}
