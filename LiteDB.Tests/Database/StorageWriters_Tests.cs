using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// Several writers and readers of one stored file, and engines that wrap another engine.
    /// </summary>
    public class StorageWriters_Tests
    {
        private const int Chunk = LiteFileStream<string>.MAX_CHUNK_SIZE;

        private static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 31 + i / 251 + seed)).ToArray();

        private static void Upload(ILiteDatabase db, string name, byte[] content) => db.FileStorage.Upload("file", name, new MemoryStream(content));

        private static LiteFileStream<string> Writer(ILiteDatabase db, string name, byte[] content)
        {
            var writer = db.FileStorage.OpenWrite("file", name);
            writer.Write(content, 0, content.Length);
            return writer;
        }

        private static byte[] Verify(ILiteDatabase db, string name)
        {
            var read = new MemoryStream();
            db.FileStorage.Download("file", read).Filename.Should().Be(name);
            return read.ToArray();
        }

        private static int StagedChunks(ILiteDatabase db) => db.GetCollection("_chunks").Count("_id.n < 0");

        [Theory]
        [InlineData(10)]
        [InlineData(2 * Chunk + 10)]
        public void A_writer_that_was_replaced_after_its_flush_neither_undoes_nor_mixes(int length)
        {
            using var db = new LiteDatabase(":memory:");
            var first = Writer(db, "first.bin", Bytes(length, 1));
            first.Flush();
            var idle = Writer(db, "idle.bin", Bytes(length, 2));
            idle.Flush();
            first.Write(Bytes(10, 1), 0, 10);
            Upload(db, "last.bin", Bytes(length, 3));

            idle.Dispose();
            Verify(db, "last.bin").Should().Equal(Bytes(length, 3), "nothing was written after the flush");
            Action dispose = () => first.Dispose();
            dispose.Should().Throw<LiteException>().WithMessage("*was not replaced*");
            Verify(db, "last.bin").Should().Equal(Bytes(length, 3));
            StagedChunks(db).Should().Be(0);
        }

        [Fact]
        public void Two_writers_of_a_new_file_store_the_content_of_one()
        {
            using var db = new LiteDatabase(":memory:");
            var first = Writer(db, "first.bin", Bytes(2 * Chunk, 1));
            var second = Writer(db, "second.bin", Bytes(2 * Chunk + 5, 2));
            db.FileStorage.Exists("file").Should().BeFalse();
            Action write = () => first.Write(Bytes(Chunk, 1), 0, Chunk);
            write.Should().Throw<LiteException>().WithMessage("*was not replaced*");
            first.Dispose();
            db.FileStorage.Exists("file").Should().BeFalse();
            second.Dispose();
            Verify(db, "second.bin").Should().Equal(Bytes(2 * Chunk + 5, 2));
            StagedChunks(db).Should().Be(0);
        }

        [Theory]
        [InlineData(0, "stored")]
        [InlineData(10, "stored")]
        [InlineData(Chunk + 1, "stored")]
        [InlineData(10, "opened")]
        [InlineData(10, "deleted")]
        [InlineData(Chunk + 1, "deleted")]
        public void An_earlier_writer_never_stores_over_a_later_change(int length, string change)
        {
            using var db = new LiteDatabase(":memory:");
            Upload(db, "old.bin", Bytes(5, 1));
            var first = Writer(db, "first.bin", Bytes(length, 2));
            LiteFileStream<string> second = null;
            if (change == "deleted") db.FileStorage.Delete("file").Should().BeTrue();
            else second = Writer(db, "second.bin", Bytes(7, 3));
            if (change == "stored") second.Dispose();

            Action dispose = () => first.Dispose();
            dispose.Should().Throw<LiteException>().WithMessage("*was not replaced*");
            second?.Dispose();
            if (change == "deleted") db.FileStorage.Exists("file").Should().BeFalse();
            else Verify(db, "second.bin").Should().Equal(Bytes(7, 3));
            StagedChunks(db).Should().Be(0);
        }

        [Fact]
        public void A_long_id_can_be_replaced()
        {
            using var db = new LiteDatabase(":memory:");
            var id = new string('x', 1000);
            db.FileStorage.Upload(id, "old.bin", new MemoryStream(Bytes(Chunk + 1, 1)));
            using (var writer = db.FileStorage.OpenWrite(id, "new.bin")) writer.Write(Bytes(2 * Chunk, 2), 0, 2 * Chunk);
            db.FileStorage.FindById(id).Length.Should().Be(2 * Chunk);
        }

        [Fact]
        public void A_new_file_needs_little_more_space_than_its_content()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            const int length = 40 * Chunk;
            db.Pragma("LIMIT_SIZE", length * 12L / 10);
            var part = Bytes(Chunk, 1);
            using (var writer = db.FileStorage.OpenWrite("file", "new.bin"))
            {
                for (var i = 0; i < 40; i++) writer.Write(part, 0, Chunk);
            }
            db.FileStorage.FindById("file").Length.Should().Be(length);
        }

        [Fact]
        public void A_record_that_the_engine_refuses_leaves_the_file_info_as_it_was()
        {
            using var db = new LiteDatabase(":memory:");
            Upload(db, "old.bin", Bytes(Chunk + 1, 1));
            var info = db.FileStorage.FindById("file");
            var writer = info.OpenWrite();
            writer.Write(Bytes(3 * Chunk, 2), 0, 3 * Chunk);
            info.Metadata["a\0b"] = 1;
            Action dispose = () => writer.Dispose();
            dispose.Should().Throw<LiteException>();
            (info.Length, info.Chunks).Should().Be((Chunk + 1L, 2));
        }

        [Fact]
        public void A_reader_refuses_writes_and_ignores_a_flush()
        {
            using var db = new LiteDatabase(":memory:");
            Upload(db, "a.bin", Bytes(10, 1));
            using var reader = db.FileStorage.OpenRead("file");
            Action write = () => reader.Write(new byte[1], 0, 1);
            write.Should().Throw<NotSupportedException>();
            reader.Flush();
            reader.ReadByte().Should().Be(Bytes(1, 1)[0]);
        }

        [Fact]
        public void A_flush_that_the_caller_rolled_back_does_not_come_back_on_dispose()
        {
            using var db = new LiteDatabase(":memory:");
            Upload(db, "old.bin", Bytes(Chunk + 1, 1));
            db.BeginTrans();
            var writer = Writer(db, "new.bin", Bytes(Chunk + 1, 2));
            writer.Flush();
            db.Rollback();
            writer.Dispose();
            Verify(db, "old.bin").Should().Equal(Bytes(Chunk + 1, 1));
        }

        [Fact]
        public void A_failed_replacement_leaves_the_file_info_as_it_was()
        {
            using var db = new LiteDatabase(":memory:");
            Upload(db, "old.bin", Bytes(Chunk + 1, 1));
            var info = db.FileStorage.FindById("file");
            var date = info.UploadDate;
            var writer = info.OpenWrite();
            writer.Write(Bytes(2 * Chunk, 2), 0, 2 * Chunk);
            Verify(db, "old.bin").Should().Equal(Bytes(Chunk + 1, 1), "LiteFileInfo.OpenWrite keeps the old content as well");
            db.FileStorage.Delete("file");

            Action dispose = () => writer.Dispose();
            dispose.Should().Throw<LiteException>();
            (info.Length, info.Chunks, info.UploadDate).Should().Be((Chunk + 1L, 2, date));
            writer.Length.Should().Be(0);
        }

        [Fact]
        public void A_reader_does_not_follow_a_writer_of_the_same_file_info()
        {
            using var db = new LiteDatabase(":memory:");
            Upload(db, "old.bin", Bytes(3 * Chunk, 1));
            var info = db.FileStorage.FindById("file");
            using var reader = info.OpenRead();
            var buffer = new byte[3 * Chunk];
            using (var writer = info.OpenWrite())
            {
                writer.Write(Bytes(3 * Chunk, 2), 0, 3 * Chunk);
                reader.Read(buffer, 0, Chunk + 5).Should().Be(Chunk + 5);
                buffer.Take(Chunk + 5).Should().Equal(Bytes(Chunk + 5, 1));
            }
            Action read = () => reader.Read(buffer, 0, 2 * Chunk - 5);
            read.Should().Throw<LiteException>().WithMessage("*changed while it was being read*");
        }

        [Fact]
        public void Every_version_of_a_file_has_a_later_date()
        {
            using var db = new LiteDatabase(":memory:");
            var dates = Enumerable.Range(0, 50).Select(i =>
            {
                using (Writer(db, "a.bin", new[] { (byte)i })) { }
                return db.FileStorage.FindById("file").UploadDate;
            }).ToArray();
            dates.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        }

        [Fact]
        public void An_ended_writer_refuses_writes_without_touching_the_file()
        {
            using var db = new LiteDatabase(":memory:");
            var writer = Writer(db, "a.bin", Bytes(10, 1));
            Action invalid = () => writer.Write(new byte[2], 1, 5);
            invalid.Should().Throw<ArgumentException>();
            writer.Dispose();
            writer.Dispose();
            Action write = () => writer.Write(new byte[Chunk], 0, Chunk);
            write.Should().Throw<ObjectDisposedException>();
            Action flush = () => writer.Flush();
            flush.Should().Throw<ObjectDisposedException>();
            Verify(db, "a.bin").Should().Equal(Bytes(10, 1), "a refused write does not count as content");
            db.GetCollection("_chunks").Count().Should().Be(1);
        }

        private class FailingSource : MemoryStream
        {
            internal FailingSource(byte[] content) : base(content) { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                var read = base.Read(buffer, offset, count);
                return read > 0 ? read : throw new IOException("source");
            }
        }

        [Fact]
        public void A_failed_upload_in_a_transaction_leaves_nothing_behind()
        {
            using var db = new LiteDatabase(":memory:");
            Upload(db, "old.bin", Bytes(Chunk + 1, 1));
            db.BeginTrans();
            Action upload = () => db.FileStorage.Upload("file", "new.bin", new FailingSource(Bytes(3 * Chunk, 2)));
            upload.Should().Throw<IOException>().WithMessage("source");
            StagedChunks(db).Should().Be(0);
            db.Commit().Should().BeTrue();
            Verify(db, "old.bin").Should().Equal(Bytes(Chunk + 1, 1));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_serializer_that_nests_too_deep_keeps_the_old_file(bool transaction)
        {
            var deep = false;
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(info =>
            {
                var document = ordinary.ToDocument(info);
                if (!deep) return document;
                BsonValue nested = 1;
                for (var i = 0; i < 300; i++) nested = new BsonDocument { ["a"] = nested };
                document["metadata"] = nested;
                return document;
            }, value => ordinary.ToObject<LiteFileInfo<string>>(value.AsDocument));
            using var db = new LiteDatabase(":memory:", mapper);
            Upload(db, "old.bin", Bytes(2 * Chunk, 1));
            deep = true;
            if (transaction) db.BeginTrans();
            var writer = Writer(db, "new.bin", Bytes(2 * Chunk, 2));
            Action dispose = () => writer.Dispose();
            dispose.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
            deep = false;
            if (transaction) db.Rollback();
            Verify(db, "old.bin").Should().Equal(Bytes(2 * Chunk, 1));
            StagedChunks(db).Should().Be(0);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_replacement_joins_a_transaction_with_an_open_query(bool commit)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(Enumerable.Range(1, 500).Select(i => new BsonDocument { ["_id"] = i }));
            Upload(db, "old.bin", Bytes(2 * Chunk, 1));
            db.BeginTrans();
            foreach (var row in rows.FindAll())
            {
                if (row["_id"].AsInt32 != 250) continue;
                var writer = Writer(db, "new.bin", Bytes(2 * Chunk, 2));
                writer.Flush();
                writer.Write(Bytes(Chunk, 2), 0, Chunk);
                writer.Dispose();
            }
            Verify(db, "new.bin").Length.Should().Be(3 * Chunk);
            (commit ? db.Commit() : db.Rollback()).Should().BeTrue();
            Verify(db, commit ? "new.bin" : "old.bin").Length.Should().Be(commit ? 3 * Chunk : 2 * Chunk);
        }

        /// <summary>
        /// An engine around another one that reads each source before it calls, as one that repeats a
        /// failed call does.
        /// </summary>
        internal class BufferingEngine : ILiteEngine
        {
            private readonly LiteEngine _engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });

            internal Action<string, string> Before = (operation, collection) => { };
            internal Func<bool> CommitResult;

            private T Run<T>(string operation, string collection, Func<T> call)
            {
                Before(operation, collection);
                return call();
            }

            public int Checkpoint() => _engine.Checkpoint();
            public long Rebuild(RebuildOptions options) => _engine.Rebuild(options);
            public bool BeginTrans() => _engine.BeginTrans();
            public bool Commit() => CommitResult?.Invoke() ?? _engine.Commit();
            public bool Rollback() => _engine.Rollback();
            public IBsonDataReader Query(string collection, Query query) => this.Run("query", collection, () => _engine.Query(collection, query));

            public int Insert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId)
            {
                var list = docs.ToList();
                return this.Run("insert", collection, () => _engine.Insert(collection, list, autoId));
            }

            public int Update(string collection, IEnumerable<BsonDocument> docs)
            {
                var list = docs.ToList();
                return this.Run("update", collection, () => _engine.Update(collection, list));
            }

            public int Upsert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId)
            {
                var list = docs.ToList();
                return this.Run("upsert", collection, () => _engine.Upsert(collection, list, autoId));
            }

            public int UpdateMany(string collection, BsonExpression transform, BsonExpression predicate) => _engine.UpdateMany(collection, transform, predicate);
            public int Delete(string collection, IEnumerable<BsonValue> ids) => _engine.Delete(collection, ids.ToList());
            public int DeleteMany(string collection, BsonExpression predicate) => _engine.DeleteMany(collection, predicate);
            public bool DropCollection(string name) => _engine.DropCollection(name);
            public bool RenameCollection(string name, string newName) => _engine.RenameCollection(name, newName);
            public bool EnsureIndex(string collection, string name, BsonExpression expression, bool unique) => _engine.EnsureIndex(collection, name, expression, unique);
            public bool EnsureVectorIndex(string collection, string name, BsonExpression expression, VectorIndexOptions options) => _engine.EnsureVectorIndex(collection, name, expression, options);
            public bool DropIndex(string collection, string name) => _engine.DropIndex(collection, name);
            public BsonValue Pragma(string name) => _engine.Pragma(name);
            public bool Pragma(string name, BsonValue value) => _engine.Pragma(name, value);
            public void Dispose() => _engine.Dispose();
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void A_replacement_is_atomic_on_an_engine_that_buffers_its_sources(int failing)
        {
            var engine = new BufferingEngine();
            using var db = new LiteDatabase(engine);
            Upload(db, "old.bin", Bytes(2 * Chunk, 1));
            using (Writer(db, "new.bin", Bytes(3 * Chunk + 1, 2))) { }
            Verify(db, "new.bin").Should().Equal(Bytes(3 * Chunk + 1, 2));

            var writer = Writer(db, "newer.bin", Bytes(2 * Chunk, 3));
            engine.Before = (operation, collection) =>
            {
                if (operation == "upsert" && --failing == 0) throw new InvalidOperationException("engine");
            };
            Action dispose = () => writer.Dispose();
            dispose.Should().Throw<InvalidOperationException>();
            engine.Before = (operation, collection) => { };
            Verify(db, "new.bin").Should().Equal(Bytes(3 * Chunk + 1, 2));
            StagedChunks(db).Should().Be(0);
        }

        [Fact]
        public void A_replacement_whose_transaction_was_not_committed_is_an_error()
        {
            var engine = new BufferingEngine();
            using var db = new LiteDatabase(engine);
            Upload(db, "old.bin", Bytes(2 * Chunk, 1));
            var writer = Writer(db, "new.bin", Bytes(2 * Chunk, 2));
            engine.CommitResult = () => false;
            Action dispose = () => writer.Dispose();
            dispose.Should().Throw<LiteException>().WithMessage("*was not stored*");
            engine.CommitResult = null;
            Verify(db, "old.bin").Should().Equal(Bytes(2 * Chunk, 1));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failed_read_can_be_repeated(bool seek)
        {
            var engine = new BufferingEngine();
            using var db = new LiteDatabase(engine);
            var content = Bytes(3 * Chunk, 1);
            Upload(db, "a.bin", content);
            using var reader = db.FileStorage.OpenRead("file");
            var buffer = new byte[3 * Chunk];
            reader.Read(buffer, 0, 10).Should().Be(10);
            var fail = seek ? 1 : 2;
            engine.Before = (operation, collection) =>
            {
                if (collection == "_chunks" && --fail == 0) throw new TimeoutException();
            };
            Action read = () =>
            {
                if (seek) reader.Position = 2 * Chunk + 3;
                else reader.Read(buffer, 0, buffer.Length);
            };
            read.Should().Throw<TimeoutException>();
            reader.Position.Should().Be(10);

            var rest = new MemoryStream();
            reader.CopyTo(rest);
            rest.ToArray().Should().Equal(content.Skip(10));
            reader.Position = 2 * Chunk + 3;
            reader.ReadByte().Should().Be(content[2 * Chunk + 3]);
        }

        [Fact]
        public void A_failed_write_ends_the_writer()
        {
            var engine = new BufferingEngine();
            using var db = new LiteDatabase(engine);
            Upload(db, "old.bin", Bytes(2 * Chunk, 1));
            var writer = Writer(db, "new.bin", Bytes(2 * Chunk, 2));
            engine.Before = (operation, collection) =>
            {
                if (operation == "insert") throw new TimeoutException();
            };
            Action write = () => writer.Write(new byte[Chunk], 0, Chunk);
            write.Should().Throw<TimeoutException>();
            engine.Before = (operation, collection) => { };
            write.Should().Throw<TimeoutException>("the writer repeats its first error");
            writer.Dispose();
            Verify(db, "old.bin").Should().Equal(Bytes(2 * Chunk, 1), "incomplete content is not stored");
            StagedChunks(db).Should().Be(0);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failed_write_of_a_new_file_keeps_only_what_was_flushed(bool flush)
        {
            var engine = new BufferingEngine();
            using var db = new LiteDatabase(engine);
            var writer = Writer(db, "new.bin", Bytes(Chunk, 1));
            if (flush) writer.Flush();
            writer.Write(Bytes(Chunk, 2), 0, Chunk);
            engine.Before = (operation, collection) =>
            {
                if (operation == "insert") throw new TimeoutException();
            };
            Action write = () => writer.Write(new byte[Chunk], 0, Chunk);
            write.Should().Throw<TimeoutException>();
            engine.Before = (operation, collection) => { };
            writer.Dispose();
            db.GetCollection("_chunks").Count().Should().Be(flush ? 1 : 0);
            if (flush) Verify(db, "new.bin").Should().Equal(Bytes(Chunk, 1));
        }
    }
}
