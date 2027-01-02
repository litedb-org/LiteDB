using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>The mapper and the ReadTransform run code of the caller while a file is replaced.</summary>
    public class StorageCallerCode_Tests
    {
        private const int Chunk = LiteFileStream<string>.MAX_CHUNK_SIZE;

        private static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 31 + i / 251 + seed)).ToArray();

        private static byte[] Read(ILiteDatabase db)
        {
            var read = new MemoryStream();
            db.FileStorage.Download("file", read);
            return read.ToArray();
        }

        [Theory]
        [InlineData(true, true, 10)]
        [InlineData(true, true, Chunk)]
        [InlineData(true, true, 2 * Chunk + 5)]
        [InlineData(true, false, 10)]
        [InlineData(true, false, Chunk)]
        [InlineData(false, true, 10)]
        [InlineData(false, true, Chunk)]
        [InlineData(false, false, 10)]
        [InlineData(false, false, 2 * Chunk + 5)]
        public void A_serializer_that_ends_the_transaction_changes_nothing(bool upload, bool existing, int length)
        {
            LiteDatabase db = null;
            var end = false;
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(
                info =>
                {
                    if (end) db.Rollback().Should().BeTrue();
                    return ordinary.ToDocument(info);
                },
                value => ordinary.ToObject<LiteFileInfo<string>>(value.AsDocument));
            using var file = new TempFile();
            var old = Bytes(1, 1);
            var content = Bytes(length, 2);
            using (db = new LiteDatabase(file.Filename, mapper))
            {
                if (existing) db.FileStorage.Upload("file", "old", new MemoryStream(old));
                Action store = () =>
                {
                    if (upload)
                    {
                        end = true;
                        db.FileStorage.Upload("file", "new", new MemoryStream(content));
                        return;
                    }
                    var writer = db.FileStorage.OpenWrite("file", "new");
                    writer.Write(content, 0, length);
                    end = true;
                    writer.Dispose();
                };
                store.Should().Throw<LiteException>().Which.Message.Should().Contain("not stored");
                end = false;
                Verify(db);

                db.FileStorage.Upload("file", "next", new MemoryStream(content));
                Read(db).Should().Equal(content);
                db.FileStorage.Delete("file").Should().BeTrue();
                db.GetCollection("_chunks").Count().Should().Be(0);
            }

            void Verify(ILiteDatabase current)
            {
                current.FileStorage.Exists("file").Should().Be(existing);
                if (existing) Read(current).Should().Equal(old);
            }
        }

        /// <summary>
        /// Every call of the serializer, the deserializer and the ReadTransform, one at a time, does something to
        /// the transaction. The file must then be the old one with an error, or the new one without.
        /// </summary>
        [Theory]
        [InlineData("direct", false, "serializer")]
        [InlineData("direct", false, "deserializer")]
        [InlineData("direct", false, "transform")]
        [InlineData("direct", true, "serializer")]
        [InlineData("direct", true, "deserializer")]
        [InlineData("direct", true, "transform")]
        [InlineData("shared", false, "serializer")]
        [InlineData("shared", false, "deserializer")]
        [InlineData("shared", false, "transform")]
        [InlineData("shared", true, "serializer")]
        [InlineData("shared", true, "deserializer")]
        [InlineData("shared", true, "transform")]
#if !NETFRAMEWORK
        [InlineData("coordinated", false, "serializer")]
        [InlineData("coordinated", false, "deserializer")]
        [InlineData("coordinated", false, "transform")]
        [InlineData("coordinated", true, "serializer")]
        [InlineData("coordinated", true, "deserializer")]
        [InlineData("coordinated", true, "transform")]
#endif
        public void A_replacement_is_whole_whatever_the_code_of_the_caller_does(string mode, bool inSource, string hook)
        {
            foreach (var action in new[] { "commit", "rollback", "throw" })
            foreach (var upload in new[] { true, false })
            foreach (var length in new[] { 10, Chunk + 5 })
            {
                var call = 1;
                while (Replace(mode, inSource, hook, action, upload, length, call)) call++;
                call.Should().BeGreaterThan(1, "the {0} runs", hook);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_serializer_that_ends_the_transaction_changes_nothing_on_an_engine_that_buffers_its_sources(bool commit)
        {
            LiteDatabase db = null;
            var end = false;
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(
                info =>
                {
                    if (end && commit) db.Commit();
                    else if (end) db.Rollback();
                    return ordinary.ToDocument(info);
                },
                value => ordinary.ToObject<LiteFileInfo<string>>(value.AsDocument));
            using (db = new LiteDatabase(new StorageWriters_Tests.BufferingEngine(), mapper))
            {
                db.FileStorage.Upload("file", "old", new MemoryStream(Bytes(Chunk + 1, 1)));
                var writer = db.FileStorage.OpenWrite("file", "new");
                writer.Write(Bytes(10, 2), 0, 10);
                end = true;
                Action dispose = () => writer.Dispose();
                dispose.Should().Throw<LiteException>().Which.Message.Should().Contain("not stored");
                end = false;
                Read(db).Should().Equal(Bytes(Chunk + 1, 1));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void An_error_of_the_serializer_that_ended_the_transaction_is_reported(bool transaction)
        {
            LiteDatabase db = null;
            var fail = false;
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(
                info =>
                {
                    if (fail) db.GetCollection("log").Insert(new BsonDocument { ["_id"] = 1 });
                    return ordinary.ToDocument(info);
                },
                value => ordinary.ToObject<LiteFileInfo<string>>(value.AsDocument));
            using (db = new LiteDatabase(":memory:", mapper))
            {
                db.GetCollection("log").Insert(new BsonDocument { ["_id"] = 1 });
                if (transaction) db.BeginTrans();
                var writer = db.FileStorage.OpenWrite("file", "new");
                writer.Write(new byte[10], 0, 10);
                fail = true;
                Action dispose = () => writer.Dispose();
                dispose.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                db.FileStorage.Exists("file").Should().BeFalse();
            }
        }

        private static ILiteEngine Open(string mode, EngineSettings settings, out ILiteEngine host)
        {
            host = null;
            if (mode == "direct") return new LiteEngine(settings);
            if (mode == "shared") return new SharedEngine(settings);
#if !NETFRAMEWORK
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
            host = new CoordinatedEngine(settings.Filename);
            return new CoordinatedEngine(settings);
#pragma warning restore LITEDB_EXPERIMENTAL_COORDINATOR
#else
            throw new NotSupportedException();
#endif
        }

        private static bool Replace(string mode, bool inSource, string hook, string action, bool upload, int length, int call)
        {
            ILiteDatabase db = null;
            var calls = 0;
            var armed = false;
            void Run(string running)
            {
                if (!armed || running != hook || ++calls != call) return;
                armed = false;
                if (action == "throw") throw new IOException("of the caller");
                try
                {
                    if (action == "commit") db.Commit();
                    else db.Rollback();
                }
                catch (LiteException) { }
            }

            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(
                info => { Run("serializer"); return ordinary.ToDocument(info); },
                value => { Run("deserializer"); return ordinary.ToObject<LiteFileInfo<string>>(value.AsDocument); });
            using var file = new TempFile();
            var settings = new EngineSettings
            {
                Filename = file.Filename,
                ReadTransform = (collection, value) =>
                {
                    if (collection == "_files" || collection == "_chunks") Run("transform");
                    return value;
                }
            };
            var old = Bytes(2 * Chunk + 7, 1);
            var content = Bytes(length, 2);
            Exception error = null;
            bool isNew;
            using (var engine = Open(mode, settings, out var host))
            using (host)
            using (db = new LiteDatabase(engine, mapper, disposeOnClose: false))
            {
                db.FileStorage.Upload("file", "old", new MemoryStream(old));
                void Store()
                {
                    armed = true;
                    error = Record.Exception(() =>
                    {
                        if (upload) db.FileStorage.Upload("file", "new", new MemoryStream(content));
                        else
                        {
                            var writer = db.FileStorage.OpenWrite("file", "new");
                            writer.Write(content, 0, length);
                            writer.Dispose();
                        }
                    });
                    armed = false;
                }
                System.Collections.Generic.IEnumerable<BsonDocument> Source()
                {
                    yield return new BsonDocument { ["_id"] = 1 };
                    Store();
                }
                Exception outer = null;
                if (!inSource) Store();
                else outer = Record.Exception(() => db.GetCollection("rows").Insert(Source()));

                var stored = Read(db);
                isNew = stored.Length == length;
                // After a rollback inside the insert, a replacement is stored without it: then only the insert fails.
                if (error != null || outer == null) isNew.Should().Be(error == null);
                stored.Should().Equal(isNew ? content : old, "{0} {1} {2} upload={3} {4} call {5} ended with {6}", mode, hook, action, upload, length, call, error);
                db.BeginTrans().Should().BeTrue("no transaction is left behind");
                db.Rollback();
            }
            using var reopened = new LiteDatabase(file.Filename);
            Read(reopened).Should().Equal(isNew ? content : old);
            return calls >= call;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_read_that_fails_after_the_replacement_does_not_undo_it(bool existing)
        {
            var fail = false;
            using var file = new TempFile();
            var settings = new EngineSettings
            {
                Filename = file.Filename,
                ReadTransform = (collection, value) =>
                    fail && collection == "_files" && value["filename"] == "new" ? throw new IOException("of the caller") : value
            };
            var old = Bytes(Chunk + 1, 1);
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                if (existing) db.FileStorage.Upload("file", "old", new MemoryStream(old));
                db.BeginTrans();
                var writer = db.FileStorage.OpenWrite("file", "new");
                writer.Write(new byte[10], 0, 10);
                fail = true;
                writer.Flush();
                fail = false;
                writer.Write(new byte[5], 0, 5);
                writer.Dispose();
                db.Commit().Should().BeTrue();
            }

            using var reopened = new LiteDatabase(file.Filename);
            Read(reopened).Should().Equal(new byte[15]);
        }
    }
}
