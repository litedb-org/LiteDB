using System;
using System.IO;
using LiteDB.Generated;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests
{
    [TestClass]
    [DoNotParallelize]
    public sealed class GeneratedMapperOwnershipTests
    {
        [TestMethod]
        public void DefaultDatabaseMapper_UsesTheGeneratedRegistrationsOfGlobal()
        {
            var previous = BsonMapper.Global;
            var path = SourceGeneratedMappingTestHelper.GetDatabasePath();
            try
            {
                var global = new BsonMapper();
                LiteDbGeneratedMappings.Register(global);
                BsonMapper.Global = global;
                using (var database = new LiteDatabase(path))
                using (var other = new LiteDatabase(new MemoryStream()))
                {
                    var collection = database.GetGeneratedCollection<GeneratedRecord>("records");
                    var otherCollection = other.GetGeneratedCollection<GeneratedRecord>("records");
                    Assert.AreSame(global, database.Mapper);
                    Assert.AreSame(global, other.Mapper);
                    Assert.AreSame(collection.EntityMapper, otherCollection.EntityMapper);
                    collection.Insert(new GeneratedRecord { Name = "preserved" });
                    Assert.AreEqual("preserved", collection.Query().Where(x => x.Id == 1).Select(x => x.Name).First());
                    Assert.AreEqual(0, otherCollection.Count());

                    // A database with its own mapper keeps its own metadata.
                    var own = new BsonMapper();
                    LiteDbGeneratedMappings.Register(own);
                    using var isolated = new LiteDatabase(new MemoryStream(), own);
                    var isolatedCollection = isolated.GetGeneratedCollection<GeneratedRecord>("records");
                    Assert.AreNotSame(collection.EntityMapper, isolatedCollection.EntityMapper);
                    isolatedCollection.EntityMapper.Id.AutoId = false;
                    Assert.IsTrue(collection.EntityMapper.Id.AutoId);
                }
                using var reopened = new LiteDatabase(path);
                Assert.AreEqual("preserved", reopened.GetGeneratedCollection<GeneratedRecord>("records").FindById(1).Name);
            }
            finally
            {
                BsonMapper.Global = previous;
                File.Delete(path);
            }
        }

        [TestMethod]
        public void DefaultDatabaseMapper_PreservesGeneratedConfigurationRejection()
        {
            var previous = BsonMapper.Global;
            try
            {
                var global = new BsonMapper();
                LiteDbGeneratedMappings.Register(global);
                global.RegisterType<Uri>(value => value.ToString(), value => new Uri(value.AsString));
                BsonMapper.Global = global;
                using var database = new LiteDatabase(new MemoryStream());
                Assert.ThrowsException<InvalidOperationException>(() =>
                    database.GetGeneratedCollection<GeneratedRecord>("records"));
            }
            finally
            {
                BsonMapper.Global = previous;
            }
        }
    }
}
