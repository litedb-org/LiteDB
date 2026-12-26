using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>A mapper of the caller that changes the raw documents of the file storage.</summary>
    public class StorageMappedFields_Tests
    {
        private const int Chunk = LiteFileStream<string>.MAX_CHUNK_SIZE;

        private sealed class DocumentMapper : BsonMapper
        {
            internal Func<BsonDocument, BsonDocument> Map = document => document;

            public override BsonDocument ToDocument<T>(T entity) =>
                typeof(T) == typeof(BsonDocument) ? this.Map(base.ToDocument(entity)) : base.ToDocument(entity);
        }

        private static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 31 + i / 251 + seed)).ToArray();

        private static byte[] Read(ILiteDatabase db)
        {
            var read = new MemoryStream();
            db.FileStorage.Download("file", read);
            return read.ToArray();
        }

        private static byte[] Encrypt(byte[] data) => data.Select(x => (byte)(x ^ 90)).ToArray();

        private static BsonDocument Convert(BsonDocument document, bool encrypt, bool store)
        {
            var result = new BsonDocument();
            foreach (var field in document.ToArray())
            {
                if (field.Key == "_id") result["_id"] = field.Value;
                else if (!encrypt) result[store ? "x_" + field.Key : field.Key.Substring(2)] = field.Value;
                else if (store) result[field.Key] = Encrypt(BsonSerializer.Serialize(new BsonDocument { ["v"] = field.Value }));
                else result[field.Key] = BsonSerializer.Deserialize(Encrypt(field.Value.AsBinary))["v"];
            }
            return result;
        }

        [Theory]
        [InlineData(true, 0)]
        [InlineData(true, 5)]
        [InlineData(true, Chunk)]
        [InlineData(true, 2 * Chunk + 5)]
        [InlineData(false, 0)]
        [InlineData(false, 5)]
        [InlineData(false, Chunk)]
        [InlineData(false, 2 * Chunk + 5)]
        public void Files_can_be_stored_with_encrypted_or_renamed_fields(bool encrypt, int length)
        {
            var settings = new EngineSettings
            {
                DataStream = new MemoryStream(),
                ReadTransform = (collection, value) =>
                    value is BsonDocument document && (collection == "_files" || collection == "_chunks") ? Convert(document, encrypt, false) : value
            };
            var mapper = new DocumentMapper { Map = document => Convert(document, encrypt, true) };
            using var db = new LiteDatabase(new LiteEngine(settings), mapper);
            for (var seed = 1; seed < 3; seed++)
            {
                db.FileStorage.Upload("file", "upload", new MemoryStream(Bytes(length, seed)));
                Read(db).Should().Equal(Bytes(length, seed));
            }
            using (var writer = db.FileStorage.OpenWrite("file", "write"))
            {
                writer.Write(Bytes(length, 3), 0, length / 2);
                writer.Flush();
                writer.Write(Bytes(length, 3), length / 2, length - length / 2);
            }
            Read(db).Should().Equal(Bytes(length, 3));
        }

        [Theory]
        [InlineData("open", true)]
        [InlineData("open", false)]
        [InlineData("empty", true)]
        [InlineData("empty", false)]
        [InlineData("upload", true)]
        [InlineData("delete", true)]
        public void A_writer_that_loses_the_file_while_it_stores_a_chunk_takes_the_chunk_back(string nested, bool existing)
        {
            var mapper = new DocumentMapper();
            using var db = new LiteDatabase(new MemoryStream(), mapper);
            if (existing) db.FileStorage.Upload("file", "old", new MemoryStream(Bytes(3, 1)));
            db.BeginTrans().Should().BeTrue();
            db.GetCollection("log").Insert(new BsonDocument());
            Stream next = null;
            var ran = false;
            mapper.Map = document =>
            {
                if (ran || !document.ContainsKey("data")) return document;
                ran = true;
                if (nested == "open") next = db.FileStorage.OpenWrite("file", "nested");
                else if (nested == "delete") db.FileStorage.Delete("file");
                else db.FileStorage.Upload("file", "nested", new MemoryStream(Bytes(nested == "empty" ? 0 : 4, 3)));
                return document;
            };
            Action upload = () => db.FileStorage.Upload("file", "new", new MemoryStream(Bytes(Chunk + 5, 2)));
            upload.Should().Throw<LiteException>();
            if (next != null)
            {
                next.Write(Bytes(Chunk + 9, 3), 0, Chunk + 9);
                next.Dispose();
                Read(db).Should().Equal(Bytes(Chunk + 9, 3));
            }

            db.Commit().Should().BeTrue();
            db.GetCollection("log").Count().Should().Be(1);
            var record = db.GetCollection("_files").FindById("file");
            db.GetCollection("_chunks").Count().Should().Be(record == null ? 0 : record["chunks"].AsInt32);
        }
    }
}
