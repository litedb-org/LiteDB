using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// The locks a file writer takes, and what it does when it does not get them.
    /// </summary>
    public class StorageWriterLocks_Tests
    {
        private const int Chunk = LiteFileStream<string>.MAX_CHUNK_SIZE;

        private static byte[] Read(ILiteDatabase db)
        {
            var read = new MemoryStream();
            db.FileStorage.Download("file", read);
            return read.ToArray();
        }

        [Fact]
        public void A_write_that_timed_out_never_stores_a_part_of_the_file()
        {
            using var db = new LiteDatabase(":memory:");
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(new byte[] { 1, 2, 3 }));
            db.FileStorage.Upload("other", "other.bin", new MemoryStream(new byte[] { 1 }));
            db.Pragma("TIMEOUT", 1);
            var writer = db.FileStorage.OpenWrite("file", "new.bin");
            writer.Write(new byte[Chunk], 0, Chunk);
            using var locked = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                db.BeginTrans();
                db.FileStorage.Delete("other");
                locked.Set();
                release.Wait();
                db.Rollback();
            }) { IsBackground = true };
            thread.Start();
            locked.Wait();
            Action write = () => writer.Write(new byte[Chunk], 0, Chunk);
            write.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
            release.Set();
            thread.Join();

            writer.Dispose();

            Read(db).Should().Equal(1, 2, 3);
            db.FileStorage.Upload("file", "last.bin", new MemoryStream(new byte[] { 4 }));
            db.GetCollection("_chunks").Count().Should().Be(2);
        }

        [Fact]
        public void A_whole_chunk_after_a_flush_is_not_dropped_silently()
        {
            using var db = new LiteDatabase(":memory:");
            var writer = db.FileStorage.OpenWrite("file", "first.bin");
            writer.WriteByte(1);
            writer.Flush();
            writer.Write(new byte[Chunk], 0, Chunk);
            db.FileStorage.Upload("file", "second.bin", new MemoryStream(new byte[] { 2 }));
            Action dispose = () => writer.Dispose();
            dispose.Should().Throw<LiteException>().WithMessage("*was not replaced*");
            Read(db).Should().Equal(2);
        }

        [Fact]
        public void A_later_writer_is_not_disturbed_when_a_flushed_one_ends()
        {
            using var db = new LiteDatabase(":memory:");
            var first = db.FileStorage.OpenWrite("file", "first.bin");
            first.WriteByte(1);
            first.Flush();
            var second = db.FileStorage.OpenWrite("file", "second.bin");
            second.WriteByte(2);
            first.Dispose();
            Read(db).Should().Equal(1);
            second.Dispose();
            Read(db).Should().Equal(2);
        }

        [Fact]
        public void A_writer_in_a_transaction_locks_the_files_before_the_chunks()
        {
            using var db = new LiteDatabase(":memory:");
            db.Pragma("TIMEOUT", 1);
            db.FileStorage.Upload("other", "other.bin", new MemoryStream(new byte[] { 1 }));
            var writer = db.FileStorage.OpenWrite("file", "new.bin");
            db.BeginTrans();
            writer.Write(new byte[Chunk], 0, Chunk);

            // Without the lock of the files the other thread would take it, and wait for the chunks holding it.
            Exception error = null;
            var thread = new Thread(() => error = Record.Exception(() =>
                db.FileStorage.SetMetadata("other", new BsonDocument()))) { IsBackground = true };
            thread.Start();
            thread.Join();
            error.Should().BeOfType<LiteException>().Which.Message.Should().Contain("_files");

            writer.Dispose();
            db.Commit().Should().BeTrue();
            Read(db).Length.Should().Be(Chunk);
        }

        private sealed class Interfering : Stream
        {
            private Action _action;

            internal Interfering(Action action) => _action = action;

            public override int Read(byte[] buffer, int offset, int count)
            {
                var action = _action;
                _action = null;
                action?.Invoke();
                return 0;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [Fact]
        public void An_empty_upload_whose_source_stores_the_same_file_is_refused()
        {
            using var db = new LiteDatabase(":memory:");
            Action upload = () => db.FileStorage.Upload("file", "outer.bin", new Interfering(() =>
                db.FileStorage.Upload("file", "inner.bin", new MemoryStream(new byte[] { 1 }))));
            upload.Should().Throw<LiteException>().WithMessage("*was not replaced*");
            db.FileStorage.Exists("file").Should().BeFalse();
            db.GetCollection("_chunks").Count().Should().Be(0);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Chunks_of_refused_writers_are_removed(bool dispose)
        {
            using var db = new LiteDatabase(":memory:");
            var first = db.FileStorage.OpenWrite("file", "first.bin");
            first.WriteByte(1);
            first.Flush();
            first.Write(new byte[2 * Chunk], 0, 2 * Chunk);
            var second = db.FileStorage.OpenWrite("file", "second.bin");
            Record.Exception(() => first.Dispose()).Should().BeOfType<LiteException>();
            if (dispose)
            {
                second.WriteByte(2);
                second.Dispose();
            }
            Read(db).Should().Equal((byte)(dispose ? 2 : 1));
            db.GetCollection("_chunks").Count("_id.n >= 0").Should().Be(1);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("1")]
        [InlineData("-1")]
        public void A_writer_that_stores_nothing_keeps_the_chunks_of_a_damaged_record(string count)
        {
            using var db = new LiteDatabase(":memory:");
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(new byte[2 * Chunk]));
            db.Execute("UPDATE _files SET chunks = " + count);
            var first = db.FileStorage.OpenWrite("file", "first.bin");
            first.Discard();
            db.GetCollection("_chunks").Count().Should().Be(2);
        }

        [Theory]
        [InlineData(" a.txt ", "a.txt")]
        [InlineData("dir/", null)]
        [InlineData("b.txt", "b.txt")]
        public void A_file_can_be_read_through_its_info_whatever_name_is_stored(string name, string stored)
        {
            using var db = new LiteDatabase(":memory:");
            byte[] content(LiteFileInfo<string> info)
            {
                var read = new MemoryStream();
                info.CopyTo(read);
                return read.ToArray();
            }
            content(db.FileStorage.Upload("file", name, new MemoryStream(new byte[] { 1 }))).Should().Equal(1);
            db.FileStorage.FindById("file").Filename.Should().Be(stored);
            using var writer = db.FileStorage.OpenWrite("file", "other.txt");
            writer.WriteByte(2);
            content(writer.FileInfo).Should().Equal(new byte[] { 1 }, "nothing is replaced before the flush");
            writer.Flush();
            content(writer.FileInfo).Should().Equal(2);
            content(db.FileStorage.FindAll().Single()).Should().Equal(2);
        }
    }
}
