using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>A mapper of the caller that ends the transaction while it converts a document of the file storage.</summary>
    public class StorageMapper_Tests
    {
        private const int Chunk = LiteFileStream<string>.MAX_CHUNK_SIZE;

        private sealed class HookedMapper : BsonMapper
        {
            internal Action Hook = () => { };
            internal Action<object> Converting = _ => { };

            public override BsonDocument ToDocument<T>(T entity)
            {
                this.Hook();
                this.Converting(entity);
                return base.ToDocument(entity);
            }
        }

        private static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 31 + i / 251 + seed)).ToArray();

        private static byte[] Read(ILiteDatabase db)
        {
            var read = new MemoryStream();
            db.FileStorage.Download("file", read);
            return read.ToArray();
        }

        private static ILiteEngine Open(string mode, EngineSettings settings) =>
            mode == "shared" ? new SharedEngine(settings) : (ILiteEngine)new LiteEngine(settings);

        /// <summary>
        /// The transaction ends in each call of a hook, one call at a time. The file is whole after each, and a
        /// transaction that the hook begins instead keeps what it wrote.
        /// </summary>
        [Theory]
        [InlineData("direct", "mapper", "write", true, false)]
        [InlineData("direct", "mapper", "write", true, true)]
        [InlineData("direct", "mapper", "write", false, false)]
        [InlineData("direct", "mapper", "write", false, true)]
        [InlineData("direct", "mapper", "upload", true, false)]
        [InlineData("direct", "mapper", "upload", true, true)]
        [InlineData("direct", "mapper", "upload", false, false)]
        [InlineData("direct", "mapper", "upload", false, true)]
        [InlineData("direct", "transform", "write", true, false)]
        [InlineData("direct", "transform", "write", true, true)]
        [InlineData("direct", "transform", "write", false, false)]
        [InlineData("direct", "transform", "write", false, true)]
        [InlineData("direct", "transform", "upload", true, false)]
        [InlineData("direct", "transform", "upload", true, true)]
        [InlineData("direct", "transform", "upload", false, false)]
        [InlineData("direct", "transform", "upload", false, true)]
        [InlineData("shared", "mapper", "write", true, false)]
        [InlineData("shared", "mapper", "write", true, true)]
        [InlineData("shared", "mapper", "write", false, false)]
        [InlineData("shared", "mapper", "write", false, true)]
        [InlineData("shared", "mapper", "upload", false, false)]
        [InlineData("shared", "mapper", "upload", false, true)]
        [InlineData("shared", "transform", "write", false, false)]
        [InlineData("shared", "transform", "write", false, true)]
        [InlineData("shared", "transform", "upload", false, false)]
        [InlineData("shared", "transform", "upload", false, true)]
        public void A_transaction_that_replaces_the_one_of_a_file_keeps_its_work(string mode, string hook, string action, bool transaction, bool fails)
        {
            var old = Bytes(Chunk + 7, 1);
            var content = Bytes(2 * Chunk + 9, 2);
            for (var call = 1; ; call++)
            {
                var calls = 0;
                var armed = false;
                var begun = false;
                ILiteDatabase db = null;
                void Run()
                {
                    if (!armed || ++calls != call) return;
                    armed = false;
                    db.Rollback();
                    begun = db.BeginTrans();
                    if (begun) db.GetCollection("log").Insert(new BsonDocument { ["_id"] = call });
                    if (fails) throw new IOException("of the caller");
                }

                var mapper = new HookedMapper();
                if (hook == "mapper") mapper.Hook = Run;
                using var file = new TempFile();
                var settings = new EngineSettings { Filename = file.Filename };
                if (hook == "transform") settings.ReadTransform = (collection, value) => { Run(); return value; };
                using (var engine = Open(mode, settings))
                using (db = new LiteDatabase(engine, mapper, disposeOnClose: false))
                {
                    db.FileStorage.Upload("file", "old", new MemoryStream(old));
                    if (transaction) db.BeginTrans().Should().BeTrue();
                    armed = true;
                    var error = Record.Exception(() =>
                    {
                        if (action == "upload") db.FileStorage.Upload("file", "new", new MemoryStream(content));
                        else
                        {
                            using var writer = db.FileStorage.OpenWrite("file", "new");
                            writer.Write(content, 0, 10);
                            writer.Flush();
                            writer.Write(content, 10, content.Length - 10);
                        }
                    });
                    armed = false;
                    var because = $"call {call} ended with {error}";
                    if (begun)
                    {
                        db.Commit().Should().BeTrue(because);
                        db.GetCollection("log").Exists(x => x["_id"] == call).Should().BeTrue(because);
                    }
                    else db.Commit();

                    var stored = Read(db);
                    if (error == null) stored.Should().Equal(content, because);
                    else stored.Length.Should().BeOneOf(new[] { old.Length, 10 }, because);
                    stored.Should().Equal(stored.Length == old.Length ? old : content.Take(stored.Length), because);

                    db.FileStorage.Upload("file", "next", new MemoryStream(content));
                    Read(db).Should().Equal(content);
                    db.BeginTrans().Should().BeTrue("no transaction is left behind");
                    db.Rollback();
                }
                if (calls < call) break;
            }
        }

        /// <summary>
        /// This engine reads the documents before its operation begins. A mapper that fails then leaves the transaction
        /// of the file open, which must not be taken for one of the caller.
        /// </summary>
        [Theory]
        [InlineData("filename", false)]
        [InlineData("data", true)]
        [InlineData("filename", true)]
        public void A_failure_before_the_write_of_another_engine_leaves_no_transaction(string field, bool upload)
        {
            var mapper = new HookedMapper();
            using var db = new LiteDatabase(new StorageWriters_Tests.BufferingEngine(), mapper);
            db.FileStorage.Upload("file", "old", new MemoryStream(Bytes(5, 1)));
            mapper.Converting = entity =>
            {
                if (entity is LiteFileInfo<string> ? field == "filename" : entity is BsonDocument document && document.ContainsKey(field)) throw new IOException("of the caller");
            };
            var error = Record.Exception(() =>
            {
                if (upload) db.FileStorage.Upload("file", "new", new MemoryStream(Bytes(Chunk + 1, 2)));
                else
                {
                    using var writer = db.FileStorage.OpenWrite("file", "new");
                    writer.Write(new byte[10], 0, 10);
                }
            });
            mapper.Converting = _ => { };
            error.Should().BeOfType<IOException>();
            db.BeginTrans().Should().BeTrue();
            db.Rollback();
            Read(db).Should().Equal(Bytes(5, 1));
        }

        [Fact]
        public void A_failed_writer_does_not_wait_for_a_lock_inside_the_transaction_of_the_caller()
        {
            var mapper = new HookedMapper();
            using var db = new LiteDatabase(new MemoryStream(), mapper);
            db.Pragma("TIMEOUT", 1);
            db.FileStorage.Upload("file", "old", new MemoryStream(Bytes(5, 1)));
            var writer = db.FileStorage.OpenWrite("file", "new");
            writer.WriteByte(1);
            using var held = new ManualResetEventSlim();
            using var done = new ManualResetEventSlim();
            var other = new Thread(() =>
            {
                db.BeginTrans();
                db.GetCollection("_files").Insert(new BsonDocument { ["_id"] = "other" });
                held.Set();
                done.Wait();
                db.Rollback();
            });
            mapper.Hook = () =>
            {
                mapper.Hook = () => { };
                db.Rollback().Should().BeTrue();
                db.BeginTrans().Should().BeTrue();
                db.GetCollection("log").Insert(new BsonDocument { ["_id"] = 1 });
                other.Start();
                held.Wait();
            };
            Action flush = () => writer.Flush();
            flush.Should().Throw<LiteException>();
            done.Set();
            other.Join();
            db.Commit().Should().BeTrue();
            db.GetCollection("log").Count().Should().Be(1);
            Read(db).Should().Equal(Bytes(5, 1));
        }

        /// <summary>The mapper stores, opens or deletes the same file in each of its calls, one at a time.</summary>
        [Theory]
        [InlineData("upload", false)]
        [InlineData("empty", false)]
        [InlineData("open", false)]
        [InlineData("flush", false)]
        [InlineData("delete", false)]
        [InlineData("upload", true)]
        [InlineData("empty", true)]
        [InlineData("open", true)]
        [InlineData("flush", true)]
        [InlineData("delete", true)]
        public void A_mapper_that_takes_the_file_over_leaves_a_whole_file(string nested, bool transaction)
        {
            foreach (var action in new[] { "upload", "write", "flush" })
            foreach (var length in new[] { 0, 1, Chunk + 1 })
            foreach (var existing in new[] { true, false })
            {
                for (var call = 1; ; call++)
                {
                    var calls = 0;
                    var armed = false;
                    var mapper = new HookedMapper();
                    using var db = new LiteDatabase(new MemoryStream(), mapper);
                    var old = Bytes(Chunk + 7, 1);
                    var content = Bytes(length, 2);
                    var other = nested == "empty" ? new byte[0] : Bytes(Chunk + 3, 3);
                    if (existing) db.FileStorage.Upload("file", "old", new MemoryStream(old));
                    Stream next = null;
                    mapper.Hook = () =>
                    {
                        if (!armed || ++calls != call) return;
                        armed = false;
                        if (nested == "delete") db.FileStorage.Delete("file");
                        else if (nested == "upload" || nested == "empty") db.FileStorage.Upload("file", "nested", new MemoryStream(other));
                        else
                        {
                            next = db.FileStorage.OpenWrite("file", "nested");
                            if (nested == "open") return;
                            next.Write(other, 0, other.Length);
                            next.Flush();
                        }
                    };
                    if (transaction) db.BeginTrans();
                    armed = true;
                    var error = Record.Exception(() =>
                    {
                        if (action == "upload")
                        {
                            db.FileStorage.Upload("file", "new", new MemoryStream(content));
                            return;
                        }
                        using var writer = db.FileStorage.OpenWrite("file", "new");
                        writer.Write(content, 0, length / 2);
                        if (action == "flush") writer.Flush();
                        writer.Write(content, length / 2, length - length / 2);
                    });
                    armed = false;
                    db.Commit();
                    var because = $"{action} {length} existing={existing} call {call} ended with {error}";
                    var allowed = new[] { content, content.Take(length / 2).ToArray(), other, old };
                    if (db.FileStorage.Exists("file"))
                    {
                        byte[] stored = null;
                        Record.Exception(() => stored = Read(db)).Should().BeNull(because);
                        allowed.Any(x => x.SequenceEqual(stored)).Should().BeTrue(because);
                    }
                    if (next != null) Record.Exception(() => next.Dispose());
                    if (db.FileStorage.Exists("file"))
                        Record.Exception(() => Read(db)).Should().BeNull(because);
                    db.FileStorage.Upload("file", "last", new MemoryStream(old));
                    Read(db).Should().Equal(old, because);
                    db.GetCollection("_chunks").Count().Should().Be(2, because);
                    if (calls < call) break;
                }
            }
        }

        public class Key
        {
            public string Value { get; set; }
        }

        [Theory]
        [InlineData("direct", "metadata")]
        [InlineData("shared", "metadata")]
        [InlineData("direct", "id")]
        [InlineData("shared", "id")]
        public void Any_code_of_the_caller_in_an_upload_can_replace_its_transaction(string mode, string hook)
        {
            for (var call = 1; ; call++)
            {
                using var file = new TempFile();
                var mapper = new HookedMapper();
                var calls = 0;
                var armed = false;
                var begun = false;
                ILiteDatabase db = null;
                void Run()
                {
                    if (!armed || ++calls != call) return;
                    armed = false;
                    db.Rollback();
                    begun = db.BeginTrans();
                    if (begun) db.GetCollection("log").Insert(new BsonDocument { ["_id"] = call });
                    throw new IOException("of the caller");
                }
                if (hook == "metadata") mapper.Hook = Run;
                mapper.RegisterType<Key>(k => { if (hook == "id") Run(); return k.Value; }, v => new Key { Value = v.AsString });
                var settings = new EngineSettings { Filename = file.Filename };
                using var engine = Open(mode, settings);
                using (db = new LiteDatabase(engine, mapper, disposeOnClose: false))
                {
                    var storage = db.GetStorage<Key>();
                    var key = new Key { Value = "file" };
                    storage.Upload(key, "old", new MemoryStream(Bytes(5, 1)));
                    armed = true;
                    var metadata = hook == "metadata" ? new BsonDocument { ["x"] = new string('a', 300000) } : null;
                    var error = Record.Exception(() => storage.Upload(key, "new", new MemoryStream(Bytes(9, 2)), metadata));
                    armed = false;
                    var because = $"call {call}: {error}";
                    if (begun)
                    {
                        db.Commit().Should().BeTrue(because);
                        db.GetCollection("log").Count().Should().Be(1, because);
                    }
                }
                if (calls < call) break;
            }
        }

        /// <summary>
        /// Earlier builds of 6.0 stage the chunks of a replacement from the lowest number up. What an interrupted writer
        /// of this version leaves must not be in their way.
        /// </summary>
        [Fact]
        public void Chunks_of_an_interrupted_writer_do_not_collide_with_those_of_an_earlier_build()
        {
            using var db = new LiteDatabase(":memory:");
            db.FileStorage.Upload("file", "old", new MemoryStream(Bytes(10, 1)));
            var writer = db.FileStorage.OpenWrite("file", "new");
            writer.Write(new byte[3 * Chunk], 0, 3 * Chunk);
            var chunks = db.GetCollection("_chunks");
            var numbers = chunks.FindAll().Select(x => x["_id"]["n"].AsInt32).ToArray();
            numbers.Should().BeEquivalentTo(new[] { 0, -1, -2, -3, -4 });

            for (var number = 0; number < 3; number++)
                chunks.Insert(new BsonDocument { ["_id"] = new BsonDocument { ["f"] = "file", ["n"] = int.MinValue + number } });
            db.FileStorage.Upload("file", "next", new MemoryStream(Bytes(20, 2)));
            Read(db).Should().Equal(Bytes(20, 2));
            chunks.Count().Should().Be(1);
        }
    }
}
