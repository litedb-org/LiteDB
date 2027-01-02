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
            internal bool AllTypes;
            internal bool Raw;

            public override BsonDocument ToDocument<T>(T entity) =>
                this.AllTypes || typeof(T) == typeof(BsonDocument) ? this.Map(base.ToDocument(entity)) : base.ToDocument(entity);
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
                if (field.Key != "_id" && !store && (encrypt ? !field.Value.IsBinary : !field.Key.StartsWith("x_")))
                    throw new InvalidOperationException("Unconverted field " + field.Key);
                if (field.Key == "_id") result["_id"] = field.Value;
                else if (!encrypt) result[store ? "x_" + field.Key : field.Key.Substring(2)] = field.Value;
                else if (store) result[field.Key] = Encrypt(BsonSerializer.Serialize(new BsonDocument { ["v"] = field.Value }));
                else result[field.Key] = BsonSerializer.Deserialize(Encrypt(field.Value.AsBinary))["v"];
            }
            return result;
        }

        private static LiteDatabase Open(string file, bool shared, bool encrypt, bool allTypes, out DocumentMapper mapper)
        {
            var mapping = new DocumentMapper { AllTypes = allTypes, Map = document => Convert(document, encrypt, true) };
            var settings = new EngineSettings
            {
                Filename = file,
                ReadTransform = (collection, value) => !mapping.Raw && value is BsonDocument document && (collection == "_chunks" || allTypes && collection == "_files")
                    ? Convert(document, encrypt, false)
                    : value
            };
            mapper = mapping;
            return new LiteDatabase(shared ? new SharedEngine(settings) : (ILiteEngine)new LiteEngine(settings), mapper);
        }

        /// <summary>Each stored chunk and record is converted once, whichever way it takes, and nothing else is.</summary>
        [Theory]
        [InlineData(false, true, true)]
        [InlineData(false, true, false)]
        [InlineData(false, false, true)]
        [InlineData(false, false, false)]
        [InlineData(true, true, true)]
        [InlineData(true, false, false)]
        public void Files_can_be_stored_with_encrypted_or_renamed_fields(bool shared, bool encrypt, bool allTypes)
        {
            foreach (var length in new[] { 0, 5, Chunk, 2 * Chunk + 5 })
            {
                using var file = new TempFile();
                using var db = Open(file.Filename, shared, encrypt, allTypes, out _);
                for (var seed = 1; seed < 4; seed++)
                {
                    if (seed == 3) db.BeginTrans().Should().BeTrue();
                    db.FileStorage.Upload("file", "upload", new MemoryStream(Bytes(length, seed)));
                    Read(db).Should().Equal(Bytes(length, seed));
                }
                db.Commit().Should().BeTrue();
                foreach (var name in new[] { "file", "other" })
                {
                    using var writer = db.FileStorage.OpenWrite(name, "write");
                    writer.Write(Bytes(length, 4), 0, length / 2);
                    writer.Flush();
                    writer.Write(Bytes(length, 4), length / 2, length - length / 2);
                }
                db.FileStorage.Delete("other").Should().BeTrue();
                db.FileStorage.Exists("other").Should().BeFalse();
                db.FileStorage.Exists("file").Should().BeTrue();
                db.FileStorage.SetMetadata("file", new BsonDocument { ["k"] = 1 }).Should().BeTrue();
                db.FileStorage.FindById("file").Metadata["k"].AsInt32.Should().Be(1);
                Read(db).Should().Equal(Bytes(length, 4));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_failed_writer_removes_its_chunks_behind_a_converted_record(bool encrypt)
        {
            using var file = new TempFile();
            using var db = Open(file.Filename, false, encrypt, true, out var mapper);
            var writer = db.FileStorage.OpenWrite("file", "new");
            writer.WriteByte(1);
            writer.Flush();
            writer.Write(new byte[Chunk], 0, Chunk);
            Count().Should().Be(3);
            var convert = mapper.Map;
            mapper.Map = document => document.ContainsKey("data") ? throw new IOException("of the caller") : convert(document);
            Action write = () => writer.Write(new byte[Chunk], 0, Chunk);
            write.Should().Throw<IOException>();
            mapper.Map = convert;
            Count().Should().Be(1);
            Read(db).Should().Equal(1);

            int Count()
            {
                mapper.Raw = true;
                try { return db.GetCollection("_chunks").Count(); }
                finally { mapper.Raw = false; }
            }
        }

        [Theory]
        [InlineData("upload", false)]
        [InlineData("upload", true)]
        [InlineData("write", false)]
        [InlineData("write", true)]
        [InlineData("delete", false)]
        public void A_change_of_the_metadata_does_not_overwrite_a_file_that_its_mapper_stores(string nested, bool transaction)
        {
            var mapper = new DocumentMapper { AllTypes = true };
            using var db = new LiteDatabase(new MemoryStream(), mapper);
            db.FileStorage.Upload("file", "old", new MemoryStream(Bytes(3, 1)));
            if (transaction) db.BeginTrans().Should().BeTrue();
            mapper.Map = document =>
            {
                mapper.Map = same => same;
                if (nested == "delete") db.FileStorage.Delete("file");
                else if (nested == "upload") db.FileStorage.Upload("file", "nested", new MemoryStream(Bytes(Chunk + 5, 2)));
                else using (var writer = db.FileStorage.OpenWrite("file", "nested")) writer.Write(Bytes(7, 2), 0, 7);
                return document;
            };
            var changed = false;
            var error = Record.Exception(() => changed = db.FileStorage.SetMetadata("file", new BsonDocument { ["k"] = 1 }));
            changed.Should().BeFalse();
            db.Commit();
            db.FileStorage.Exists("file").Should().Be(nested != "delete");
            if (nested == "delete") return;
            error.Should().BeOfType<LiteException>();
            Read(db).Should().Equal(Bytes(3, 1));
            db.FileStorage.SetMetadata("file", new BsonDocument { ["k"] = 1 }).Should().BeTrue();
            db.FileStorage.FindById("file").Metadata["k"].AsInt32.Should().Be(1);
        }

        private sealed class FailingOnce : MemoryStream
        {
            internal bool Armed;

            private void Check()
            {
                if (!Armed) return;
                Armed = false;
                throw new IOException("disk");
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                this.Check();
                base.Write(buffer, offset, count);
            }
#if !NETFRAMEWORK
            public override void Write(ReadOnlySpan<byte> buffer)
            {
                this.Check();
                base.Write(buffer);
            }
#endif
        }

        /// <summary>The commit of a flush is durable and the checkpoint after it fails: the cleanup must not take the chunks.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failure_after_the_commit_of_a_flush_keeps_the_file(bool existing)
        {
            using var file = new TempFile();
            var data = new FailingOnce();
            using var db = new LiteDatabase(new SharedEngine(new EngineSettings { Filename = file.Filename, DataStream = data, LogStream = new MemoryStream() }));
            db.CheckpointSize = 1;
            if (existing) db.FileStorage.Upload("file", "old", new MemoryStream(Bytes(3, 1)));
            var writer = db.FileStorage.OpenWrite("file", "new");
            writer.Write(Bytes(9, 2), 0, 9);
            data.Armed = true;
            writer.Flush(); // the log keeps the commit, so the failed checkpoint is no error of the flush
            data.Armed.Should().BeFalse();
            Read(db).Should().Equal(Bytes(9, 2));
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
