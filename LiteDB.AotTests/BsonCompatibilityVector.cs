using System;
using System.IO;
using System.Linq;

using LiteDB.Engine;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests
{
    /// <summary>
    /// Reusable compatibility vector for the ordinary mapper and its generated counterpart.
    /// The two writers intentionally use different database files, so raw evidence cannot be overwritten.
    /// Everything runs with documents stored as BSON and stored compactly, and generated entities are read both
    /// directly from the stored values and through documents.
    /// </summary>
    internal sealed class BsonCompatibilityVector<TOrdinary, TGenerated>
    {
        public required Func<TOrdinary> CreateOrdinary { get; init; }
        public required Func<TGenerated> CreateGenerated { get; init; }
        public required Func<BsonMapper> CreateOrdinaryMapper { get; init; }
        public required Func<BsonMapper> CreateGeneratedMapper { get; init; }
        public required BsonDocument Golden { get; init; }
        public required Action<TOrdinary, BsonValue> VerifyOrdinary { get; init; }
        public required Action<TGenerated, BsonValue> VerifyGenerated { get; init; }
        public string CollectionName { get; init; } = "compatibility";

        /// <summary>The entity is large enough that a compact database stores it compactly.</summary>
        public bool IsStoredCompactly { get; init; }

        public void Execute()
        {
            Execute(CompactStorageMode.Legacy);
            Execute(CompactStorageMode.Compact);
        }

        private void Execute(CompactStorageMode storage)
        {
            var ordinaryPath = Path.Combine(Path.GetTempPath(), $"litedb-ordinary-{Guid.NewGuid():N}.db");
            var generatedPath = Path.Combine(Path.GetTempPath(), $"litedb-generated-{Guid.NewGuid():N}.db");
            var ordinaryEntity = CreateOrdinary();
            var generatedEntity = CreateGenerated();
            BsonValue ordinaryId;
            BsonValue generatedId;

            try
            {
                using (var database = new LiteDatabase(Connect(ordinaryPath, storage), CreateOrdinaryMapper()))
                {
                    ordinaryId = database.GetCollection<TOrdinary>(CollectionName).Insert(ordinaryEntity);
                }

                using (var database = new LiteDatabase(Connect(generatedPath, storage), CreateGeneratedMapper()))
                {
                    generatedId = database.GetGeneratedCollection<TGenerated>(CollectionName).Insert(generatedEntity);
                }

                VerifyOrdinary(ordinaryEntity, ordinaryId);
                VerifyGenerated(generatedEntity, generatedId);

                var ordinaryDocument = ReadRaw(ordinaryPath, ordinaryId);
                var generatedDocument = ReadRaw(generatedPath, generatedId);
                BsonCompatibilityAssert.AreEqual(Golden, ordinaryDocument);
                BsonCompatibilityAssert.AreEqual(Golden, generatedDocument);
                BsonCompatibilityAssert.AreEqual(ordinaryDocument, generatedDocument);

                // The first document of a shape stays BSON. Rewrite both after more of them.
                RewriteAfterCopies(ordinaryPath, storage, ordinaryDocument);
                RewriteAfterCopies(generatedPath, storage, generatedDocument);

                foreach (var (path, id) in new[] { (ordinaryPath, ordinaryId), (generatedPath, generatedId) })
                {
                    BsonCompatibilityAssert.AreEqual(Golden, ReadRaw(path, id));
                    VerifyGeneratedRead(path, id, throughDocuments: false);
                    VerifyGeneratedRead(path, id, throughDocuments: true);

                    using var database = new LiteDatabase(path, CreateOrdinaryMapper());
                    var crossRead = database.GetCollection<TOrdinary>(CollectionName).FindById(id);
                    Assert.IsNotNull(crossRead);
                    VerifyOrdinary(crossRead, id);
                }
            }
            finally
            {
                File.Delete(ordinaryPath);
                File.Delete(generatedPath);
            }
        }

        private static ConnectionString Connect(string path, CompactStorageMode storage) =>
            new() { Filename = path, CompactStorage = storage };

        private void RewriteAfterCopies(string path, CompactStorageMode storage, BsonDocument document)
        {
            using var database = new LiteDatabase(Connect(path, storage));
            var raw = database.GetCollection(CollectionName);
            for (var copy = 0; copy < 20; copy++)
            {
                var other = new BsonDocument(document) { ["_id"] = "copy " + copy };
                raw.Insert(other);
            }
            Assert.IsTrue(raw.Update(document));
            var schemas = database.Execute("SELECT COUNT(*) FROM $dump WHERE $.pageType = 'Schema'").Single().AsDocument.Values.Single().AsInt32;
            if (storage == CompactStorageMode.Legacy) Assert.AreEqual(0, schemas);
            else if (IsStoredCompactly) Assert.IsTrue(schemas > 0, "The entity was not stored compactly.");
        }

        private void VerifyGeneratedRead(string path, BsonValue id, bool throughDocuments)
        {
            var settings = new EngineSettings { Filename = path };
            // A read transform needs documents, so generated collections go through them.
            if (throughDocuments) settings.ReadTransform = static (_, value) => value;
            using var database = new LiteDatabase(new LiteEngine(settings), CreateGeneratedMapper());
            var collection = database.GetGeneratedCollection<TGenerated>(CollectionName);

            var found = collection.FindById(id);
            Assert.IsNotNull(found);
            VerifyGenerated(found, id);
            VerifyGenerated(collection.Find(BsonExpression.Create("_id = @0", id)).Single(), id);
            VerifyGenerated(collection.Query().OrderBy("$._id").Where("$._id = @0", id).ToArray().Single(), id);
        }

        private BsonDocument ReadRaw(string path, BsonValue id)
        {
            using var database = new LiteDatabase(path);
            return database.GetCollection(CollectionName).FindById(id);
        }
    }
}
