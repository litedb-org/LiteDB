using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// Transactions that begin or end between the calls of an open file writer.
    /// </summary>
    public class StorageWriterTransactions_Tests
    {
        private const int Chunk = LiteFileStream<string>.MAX_CHUNK_SIZE;

        private static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 31 + i / 251 + seed)).ToArray();

        private static byte[] Read(ILiteDatabase db)
        {
            var read = new MemoryStream();
            db.FileStorage.Download("file", read);
            return read.ToArray();
        }

        private static void End(ILiteDatabase db, string how)
        {
            if (how == "rollback") db.Rollback().Should().BeTrue();
            else
            {
                Action refused = () => db.GetCollection("unique").Insert(new[] { new BsonDocument { ["_id"] = 1 }, new BsonDocument { ["_id"] = 1 } });
                refused.Should().Throw<LiteException>();
            }
        }

        public static IEnumerable<object[]> Flushed() =>
            from connection in new[] { ConnectionType.Direct, ConnectionType.Shared }
            from existing in new[] { true, false }
            from end in new[] { "rollback", "refused write" }
            from before in new[] { 0, 2 * Chunk }
            from flushed in new[] { 0, 10, Chunk + 5 }
            from later in new[] { 0, 10, Chunk, Chunk + 5 }
            select new object[] { connection, existing, end, before, flushed, later };

        [Theory]
        [MemberData(nameof(Flushed))]
        public void A_rolled_back_flush_never_costs_the_stored_file(ConnectionType connection, bool existing, string end, int before, int flushed, int later)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Connection = connection });
            var old = Bytes(3 * Chunk, 1);
            if (existing) db.FileStorage.Upload("file", "old.bin", new MemoryStream(old));
            var writer = db.FileStorage.OpenWrite("file", "new.bin");
            writer.Write(Bytes(before, 3), 0, before);
            db.BeginTrans().Should().BeTrue();
            writer.Write(Bytes(flushed, 2), 0, flushed);
            writer.Flush();
            End(db, end);

            Action goOn = () =>
            {
                writer.Write(Bytes(later, 2), 0, later);
                writer.Dispose();
            };
            if (later == 0) goOn.Should().NotThrow("nothing was written since the flush");
            else goOn.Should().Throw<LiteException>().WithMessage("*was not replaced*");
            writer.Dispose();

            db.FileStorage.Exists("file").Should().Be(existing);
            if (existing) Read(db).Should().Equal(old);
            db.GetCollection("_chunks").Count().Should().Be(existing ? 3 : 0, "neither chunks nor a marker stay behind");
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public void Chunks_that_were_rolled_back_are_missed_before_anything_changes(bool existing, bool transaction)
        {
            using var db = new LiteDatabase(":memory:");
            var old = Bytes(3 * Chunk, 1);
            if (existing) db.FileStorage.Upload("file", "old.bin", new MemoryStream(old));
            var writer = db.FileStorage.OpenWrite("file", "new.bin");
            db.BeginTrans();
            writer.Write(Bytes(2 * Chunk, 2), 0, 2 * Chunk);
            db.Rollback();
            if (transaction) db.BeginTrans();
            Action dispose = () => writer.Dispose();
            dispose.Should().Throw<LiteException>().WithMessage("*was not replaced*");
            if (transaction) db.Commit().Should().BeTrue();
            db.FileStorage.Exists("file").Should().Be(existing);
            if (existing) Read(db).Should().Equal(old);
            db.GetCollection("_chunks").Count().Should().Be(existing ? 3 : 0);
        }

        private sealed class Interfering : MemoryStream
        {
            private readonly Action _action;
            private int _reads;

            internal Interfering(byte[] content, Action action) : base(content) => _action = action;

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (++_reads == 2) _action();
                return base.Read(buffer, offset, count);
            }
        }

        [Theory]
        [InlineData("rollback", 100)]
        [InlineData("rollback", 3 * Chunk)]
        [InlineData("refused write", 100)]
        [InlineData("refused write", 3 * Chunk)]
        public void An_upload_whose_source_ends_its_transaction_keeps_the_old_file(string end, int oldLength)
        {
            using var db = new LiteDatabase(":memory:");
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(Bytes(oldLength, 1)));
            Action upload = () => db.FileStorage.Upload("file", "new.bin", new Interfering(Bytes(3 * Chunk, 2), () => End(db, end)));
            upload.Should().Throw<LiteException>().WithMessage("*was not stored*");
            Read(db).Should().Equal(Bytes(oldLength, 1));
            db.GetCollection("_chunks").Count().Should().Be((oldLength + Chunk - 1) / Chunk);
            db.BeginTrans().Should().BeTrue();
        }

        [Fact]
        public void A_writer_joins_a_transaction_with_an_open_query_and_an_upload_is_refused()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(Enumerable.Range(1, 300).Select(i => new BsonDocument { ["_id"] = i }));
            db.BeginTrans();
            foreach (var row in rows.FindAll())
            {
                var id = row["_id"].AsInt32;
                if (id % 100 != 0) continue;
                using (var writer = db.FileStorage.OpenWrite("file", "new.bin")) writer.Write(Bytes(2 * Chunk, id), 0, 2 * Chunk);
                Action upload = () => db.FileStorage.Upload("file", "new.bin", new MemoryStream(new byte[5]));
                upload.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.TRANSACTION_IN_USE);
            }
            Read(db).Should().Equal(Bytes(2 * Chunk, 300));
            db.Rollback().Should().BeTrue();
            db.FileStorage.Exists("file").Should().BeFalse();
        }

        [Fact]
        public void A_chunk_does_not_wait_for_a_transaction_that_changed_only_records()
        {
            using var db = new LiteDatabase(":memory:");
            db.Pragma("TIMEOUT", 3);
            db.FileStorage.Upload("other", "a.bin", new MemoryStream(Bytes(10, 1)));
            using var writer = db.FileStorage.OpenWrite("file", "new.bin");
            db.BeginTrans();
            db.FileStorage.SetMetadata("other", new BsonDocument { ["a"] = 1 }).Should().BeTrue();
            Exception error = null;
            var thread = new System.Threading.Thread(() => error = Record.Exception(() => writer.Write(Bytes(Chunk, 1), 0, Chunk))) { IsBackground = true };
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
            db.Commit();
            error.Should().BeNull();
        }

        [Fact]
        public void A_replacement_does_not_store_the_result_of_a_read_transform()
        {
            var transform = true;
            using var engine = new LiteEngine(new EngineSettings
            {
                DataStream = new MemoryStream(),
                ReadTransform = (collection, value) =>
                {
                    if (!transform || collection != "_chunks" || !(value is BsonDocument document) || !document.ContainsKey("data")) return value;
                    return new BsonDocument { ["_id"] = document["_id"], ["data"] = document["data"].AsBinary.Select(x => (byte)(x + 1)).ToArray() };
                }
            });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var content = Bytes(Chunk + 5, 2);
            for (var i = 0; i < 2; i++)
            {
                using var writer = db.FileStorage.OpenWrite("file", "new.bin");
                writer.Write(content, 0, content.Length);
            }
            transform = false;
            Read(db).Should().Equal(content);
        }

        [Fact]
        public void A_replacement_under_an_equal_id_keeps_the_stored_id()
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = ":memory:", Collation = new Collation("en-US/IgnoreCase") });
            db.FileStorage.Upload("abc", "old.bin", new MemoryStream(Bytes(10, 1)));
            using (var writer = db.FileStorage.OpenWrite("ABC", "new.bin")) writer.Write(Bytes(5, 2), 0, 5);
            db.FileStorage.Upload("Abc", "new.bin", new MemoryStream(Bytes(6, 2)));
            db.FileStorage.FindAll().Single().Id.Should().Be("abc");
            db.Execute("SELECT _id FROM _files").Single()["_id"].AsString.Should().Be("abc");
            db.FileStorage.FindById("abc").Length.Should().Be(6);
            db.FileStorage.Delete("abc").Should().BeTrue();
            db.GetCollection("_chunks").Count().Should().Be(0);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_file_can_be_read_through_the_info_of_its_upload(bool utc)
        {
            using var db = new LiteDatabase(":memory:") { UtcDate = utc };
            var content = Bytes(Chunk + 5, 1);
            var read = new MemoryStream();
            db.FileStorage.Upload("file", "a.bin", new MemoryStream(content)).CopyTo(read);
            using (var writer = db.FileStorage.OpenWrite("file", "b.bin"))
            {
                writer.Write(content, 0, content.Length);
                writer.Flush();
                writer.FileInfo.CopyTo(read);
            }
            read.ToArray().Should().Equal(content.Concat(content));
        }

        [Fact]
        public void A_name_that_a_read_transform_hides_is_stored_as_given()
        {
            var hide = true;
            using var engine = new LiteEngine(new EngineSettings
            {
                DataStream = new MemoryStream(),
                ReadTransform = (collection, value) =>
                {
                    if (!hide || collection != "_files" || !(value is BsonDocument document) || !document.ContainsKey("filename")) return value;
                    var hidden = new BsonDocument(document.ToDictionary(x => x.Key, x => x.Value));
                    hidden["filename"] = "***";
                    return hidden;
                }
            });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using (var writer = db.FileStorage.OpenWrite("file", "secret.txt"))
            {
                writer.WriteByte(1);
                writer.Flush();
                var read = new MemoryStream();
                writer.FileInfo.CopyTo(read);
                read.ToArray().Should().Equal(1);
                writer.WriteByte(2);
            }
            hide = false;
            db.FileStorage.FindById("file").Filename.Should().Be("secret.txt");
        }
    }
}
