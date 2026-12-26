using System;
using System.IO;
using System.Linq;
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

            public override BsonDocument ToDocument<T>(T entity)
            {
                this.Hook();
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
        [InlineData("direct", "mapper", "write", true)]
        [InlineData("direct", "mapper", "write", false)]
        [InlineData("direct", "mapper", "upload", true)]
        [InlineData("direct", "mapper", "upload", false)]
        [InlineData("direct", "transform", "write", true)]
        [InlineData("direct", "transform", "write", false)]
        [InlineData("direct", "transform", "upload", true)]
        [InlineData("direct", "transform", "upload", false)]
        [InlineData("shared", "mapper", "write", true)]
        [InlineData("shared", "mapper", "write", false)]
        [InlineData("shared", "mapper", "upload", false)]
        [InlineData("shared", "transform", "write", false)]
        [InlineData("shared", "transform", "upload", false)]
        public void A_transaction_that_replaces_the_one_of_a_file_keeps_its_work(string mode, string hook, string action, bool transaction)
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
                        // A successful upload that began before the hook has stored it with the file.
                        (db.Commit() || error == null).Should().BeTrue(because);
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
