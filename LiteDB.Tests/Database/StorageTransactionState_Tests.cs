using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;
#if !NETFRAMEWORK
using LiteDB.Client.Coordinated;
#endif

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// In a transaction, a file's record and its content belong to the same version (#3283).
    /// </summary>
    [Collection("coordinator")]
    public class StorageTransactionState_Tests
    {
        // Three chunks
        private const int LENGTH = 600 * 1024;

        private static Stream Content(byte value, int length = LENGTH) => new MemoryStream(Enumerable.Repeat(value, length).ToArray());

        private static void Upload(ILiteDatabase db, byte version, int length = LENGTH) =>
            db.FileStorage.Upload("f", "v" + version, Content(version, length));

        /// <summary>Read the file and return its version: the one of its record, and the one of every byte.</summary>
        private static int Read(ILiteDatabase db)
        {
            var content = new MemoryStream();
            var info = db.FileStorage.Download("f", content);
            var bytes = content.ToArray();
            bytes.Should().OnlyContain(x => x == bytes[0]);
            info.Filename.Should().Be("v" + bytes[0]);
            info.Length.Should().Be(bytes.Length);
            return bytes[0];
        }

        private static void Run(string mode, Action<ILiteDatabase, ILiteDatabase> test)
        {
            using var file = new TempFile();
            if (mode == "direct")
            {
                using var db = new LiteDatabase(file.Filename);
                test(db, db);
                Read(db);
            }
            else
            {
#if !NETFRAMEWORK
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
                using var host = new LiteDatabase(new CoordinatedEngine(file.Filename));
                using var client = new LiteDatabase(new CoordinatedEngine(file.Filename));
#pragma warning restore LITEDB_EXPERIMENTAL_COORDINATOR
                Upload(host, 9);
                test(client, host);
                Read(client);
#endif
            }
        }

        [Theory]
        [InlineData("direct", "replace")]
        [InlineData("direct", "shorter")]
        [InlineData("direct", "delete")]
        [InlineData("direct", "drop")]
#if !NETFRAMEWORK
        [InlineData("coordinated", "replace")]
        [InlineData("coordinated", "delete")]
#endif
        public void A_file_changed_after_its_record_was_read_keeps_its_old_content(string mode, string change)
        {
            Run(mode, (db, other) =>
            {
                Upload(db, 1);
                db.BeginTrans();
                db.FileStorage.FindById("f").Filename.Should().Be("v1");
                OtherThread.Run(() =>
                {
                    if (change == "delete") other.FileStorage.Delete("f").Should().BeTrue();
                    if (change == "drop")
                    {
                        other.DropCollection("_chunks");
                        other.DropCollection("_files");
                    }
                    Upload(other, 2, change == "shorter" ? 10 : LENGTH);
                    other.Checkpoint();
                    Upload(other, 3);
                    other.Checkpoint();
                });
                Read(db).Should().Be(1);
                Read(db).Should().Be(1);
                db.Commit();
                Read(db).Should().Be(3);
            });
        }

        [Theory]
        [InlineData("chunks", "metadata")]
        [InlineData("chunks", "upload")]
        [InlineData("chunks", "write")]
        [InlineData("files", "metadata")]
        [InlineData("files", "upload")]
        [InlineData("files", "write")]
        [InlineData("files", "chunk")]
        [InlineData("both", "metadata")]
        [InlineData("both", "upload")]
        [InlineData("both", "write")]
        [InlineData("both", "chunk")]
        public void A_write_after_the_change_does_not_mix_the_versions(string first, string write)
        {
            Run("direct", (db, other) =>
            {
                Upload(db, 1);
                db.FileStorage.Upload("g", "g", Content(7));
                db.BeginTrans();
                if (first != "files") db.GetCollection("_chunks").Count().Should().Be(6);
                if (first != "chunks") db.FileStorage.FindById("f").Filename.Should().Be("v1");
                OtherThread.Run(() => Upload(other, 2));

                Stream open = null;
                if (write == "metadata") db.FileStorage.SetMetadata("g", new BsonDocument { ["a"] = 1 }).Should().BeTrue();
                if (write == "upload") db.FileStorage.Upload("g", "g", Content(8));
                if (write == "chunk") db.GetCollection("_chunks").Insert(new BsonDocument { ["_id"] = "own" });
                if (write == "write")
                {
                    open = db.FileStorage.OpenWrite("g", "g");
                    open.Write(new byte[LENGTH], 0, LENGTH);
                }

                // Only the insert into _chunks leaves the record as it was first read.
                Read(db).Should().Be(write == "chunk" ? 1 : 2);
                open?.Dispose();
                Read(db).Should().Be(write == "chunk" ? 1 : 2);
                db.Commit();
                Read(db).Should().Be(2);
            });
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_record_read_outside_the_transaction_does_not_come_with_chunks_of_two_versions(bool opened)
        {
            Run("direct", (db, other) =>
            {
                Upload(db, 1);
                db.BeginTrans();
                db.GetCollection("_chunks").Count().Should().Be(3);
                LiteFileInfo<string> info = null;
                LiteFileStream<string> stream = null;
                OtherThread.Run(() =>
                {
                    Upload(other, 2);
                    info = other.FileStorage.FindById("f");
                    if (opened) stream = info.OpenRead();
                });

                var content = new MemoryStream();
                if (opened) stream.CopyTo(content);
                else info.CopyTo(content);
                content.ToArray().Should().HaveCount(LENGTH).And.OnlyContain(x => x == 2);
                db.Commit();
            });
        }

        [Fact]
        public void Own_chunks_written_before_the_record_was_read_are_seen()
        {
            Run("direct", (db, other) =>
            {
                Upload(db, 1, 10);
                db.BeginTrans();
                var chunks = db.GetCollection("_chunks");
                var chunk = chunks.FindAll().Single();
                chunk["data"] = Enumerable.Repeat((byte)7, 10).ToArray();
                chunks.Update(chunk).Should().BeTrue();
                OtherThread.Run(() => other.FileStorage.SetMetadata("f", new BsonDocument { ["a"] = 1 }).Should().BeTrue());

                var content = new MemoryStream();
                db.FileStorage.Download("f", content).Metadata["a"].AsInt32.Should().Be(1);
                content.ToArray().Should().HaveCount(10).And.OnlyContain(x => x == 7);
                db.Rollback();
            });
        }

        [Fact]
        public void A_transaction_over_its_page_limit_reads_one_version()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, TransactionPageLimit = 20 });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            Upload(db, 1);
            db.BeginTrans();
            db.FileStorage.FindById("f").Filename.Should().Be("v1");
            OtherThread.Run(() => Upload(db, 2));
            db.GetCollection("_chunks").Insert(new BsonDocument { ["_id"] = "own", ["data"] = new byte[LENGTH] });
            Read(db).Should().Be(1);
            db.GetCollection("other").Insert(Enumerable.Range(0, 500).Select(i => new BsonDocument { ["_id"] = i, ["x"] = new string('x', 1000) }));
            OtherThread.Run(() => { db.GetCollection("third").Insert(new BsonDocument()); db.Checkpoint(); });
            Read(db).Should().Be(1);
            db.Commit();
            Read(db).Should().Be(2);
            db.GetCollection("other").Count().Should().Be(500);
        }

        [Fact]
        public void A_transaction_reads_the_file_that_it_replaced_itself()
        {
            Run("direct", (db, other) =>
            {
                Upload(db, 1);
                db.BeginTrans();
                Read(db).Should().Be(1);
                OtherThread.Run(() => Upload(other, 2));
                Read(db).Should().Be(1);
                Upload(db, 3);
                Read(db).Should().Be(3);
                db.Rollback();
                Read(db).Should().Be(2);
            });
        }

        [Fact]
        public void Many_changes_beside_a_transaction_release_their_old_pages_after_it()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(file.Filename);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            Upload(db, 1);
            db.BeginTrans();
            db.GetCollection("_chunks").Count();
            OtherThread.Run(() => Upload(db, 2));
            Read(db).Should().Be(2);
            OtherThread.Run(() => { for (byte i = 3; i < 20; i++) { Upload(db, i); db.Checkpoint(); } });
            Read(db).Should().Be(2);
            db.Commit();
            db.Checkpoint();
            new FileInfo(FileHelper.GetLogFile(file.Filename)).Length.Should().Be(0, "no snapshot is left");
            Read(db).Should().Be(19);
        }
    }
}
