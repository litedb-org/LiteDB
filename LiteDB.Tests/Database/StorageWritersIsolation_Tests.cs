using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// Writers of a stored file beside other threads, inside an operation of the engine, and in a process that ends.
    /// </summary>
    public class StorageWritersIsolation_Tests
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

        [Theory]
        [InlineData(ConnectionType.Direct, false)]
        [InlineData(ConnectionType.Direct, true)]
        [InlineData(ConnectionType.Shared, false)]
        [InlineData(ConnectionType.Shared, true)]
        public void A_file_can_be_stored_while_an_insert_reads_its_documents(ConnectionType connection, bool replace)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Connection = connection }))
            {
                if (replace) Upload(db, "old.bin", Bytes(Chunk + 1, 1));
                IEnumerable<BsonDocument> source()
                {
                    Upload(db, "upload.bin", Bytes(2 * Chunk, 2));
                    Verify(db, "upload.bin").Should().Equal(Bytes(2 * Chunk, 2));
                    yield return new BsonDocument { ["_id"] = 1 };
                    using (Writer(db, "writer.bin", Bytes(3 * Chunk, 3))) { }
                    Verify(db, "writer.bin").Should().Equal(Bytes(3 * Chunk, 3));
                }
                db.GetCollection("docs").Insert(source()).Should().Be(1);
            }
            using var reopened = new LiteDatabase(file.Filename);
            Verify(reopened, "writer.bin").Should().Equal(Bytes(3 * Chunk, 3));
            reopened.GetCollection("docs").Count().Should().Be(1);
        }

        [Fact]
        public void A_writer_and_a_deletion_in_two_transactions_do_not_wait_for_each_other_in_a_circle()
        {
            using var db = new LiteDatabase(":memory:");
            db.Pragma("TIMEOUT", 5);
            Upload(db, "old.bin", Bytes(10, 1));
            db.FileStorage.Upload("other", "other.bin", new MemoryStream(Bytes(10, 1)));
            using var opened = new ManualResetEventSlim();
            using var deleting = new ManualResetEventSlim();
            Exception error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    opened.Wait();
                    db.BeginTrans();
                    deleting.Set();
                    db.FileStorage.Delete("other").Should().BeTrue();
                    db.Commit();
                }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true };
            thread.Start();
            db.BeginTrans();
            var writer = db.FileStorage.FindById("file").OpenWrite();
            writer.Write(Bytes(Chunk, 2), 0, Chunk);
            opened.Set();
            deleting.Wait();
            Thread.Sleep(200);
            writer.Dispose();
            db.Commit().Should().BeTrue();
            thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
            error.Should().BeNull();
            db.FileStorage.Exists("other").Should().BeFalse();
        }

        [Fact]
        public void Threads_that_change_one_file_never_leave_a_mixed_one()
        {
            using var db = new LiteDatabase(":memory:");
            db.Pragma("TIMEOUT", 20);
            var unexpected = new ConcurrentQueue<Exception>();
            var stored = 0;
            var threads = Enumerable.Range(1, 5).Select(seed => new Thread(() =>
            {
                for (var i = 0; i < 25; i++)
                {
                    try
                    {
                        // Every byte of a version is the same, so a mixed file shows.
                        var content = Enumerable.Repeat((byte)(seed * 40 + i), 2 * Chunk + seed).ToArray();
                        if (seed <= 2)
                        {
                            using (Writer(db, "w.bin", content)) { }
                            Interlocked.Increment(ref stored);
                        }
                        else if (seed == 3) Upload(db, "u.bin", content);
                        else if (seed == 4) db.FileStorage.Delete("file");
                        else
                        {
                            var read = new MemoryStream();
                            db.FileStorage.Download("file", read);
                            if (read.ToArray().Distinct().Count() > 1) throw new InvalidDataException("mixed");
                        }
                    }
                    catch (LiteException ex) when (ex.ErrorCode == LiteException.INVALID_FORMAT || ex.ErrorCode == LiteException.FILE_NOT_FOUND) { }
                    catch (Exception ex) { unexpected.Enqueue(ex); }
                }
            }) { IsBackground = true }).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join(TimeSpan.FromSeconds(120)).Should().BeTrue();
            unexpected.Should().BeEmpty();
            stored.Should().BeGreaterThan(0);
            using (Writer(db, "last.bin", Bytes(Chunk + 1, 9))) { }
            Verify(db, "last.bin").Should().Equal(Bytes(Chunk + 1, 9));
            db.GetCollection("_chunks").Count().Should().Be(2);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_process_that_ends_at_any_time_leaves_a_whole_file(bool replace)
        {
            var data = new MemoryStream();
            var log = new MemoryStream();
            var images = new List<(byte[] Data, byte[] Log)>();
            using (var engine = new LiteEngine(new EngineSettings { DataStream = data, LogStream = log }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                if (replace) Upload(db, "old.bin", Bytes(2 * Chunk, 1));
                db.Checkpoint();
                var writes = 0;
                engine.SimulateDiskWriteFail = _ =>
                {
                    if (writes++ % 7 == 0) images.Add((data.ToArray(), log.ToArray()));
                };
                using (Writer(db, "new.bin", Bytes(2 * Chunk + 9, 2))) { }
                engine.SimulateDiskWriteFail = null;
                images.Add((data.ToArray(), log.ToArray()));
            }
            images.Count.Should().BeGreaterThan(5);
            var seen = new HashSet<string>();
            foreach (var image in images)
            {
                using var engine = new LiteEngine(new EngineSettings { DataStream = Copy(image.Data), LogStream = Copy(image.Log) });
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                var name = db.FileStorage.FindById("file")?.Filename ?? "";
                seen.Add(name);
                if (name.Length > 0) Verify(db, name).Should().Equal(name == "new.bin" ? Bytes(2 * Chunk + 9, 2) : Bytes(2 * Chunk, 1));
                using (Writer(db, "next.bin", Bytes(Chunk + 1, 3))) { }
                Verify(db, "next.bin").Should().Equal(Bytes(Chunk + 1, 3));
                db.GetCollection("_chunks").Count().Should().Be(2, "the next writer removes what was left behind");
            }
            seen.Should().BeEquivalentTo(replace ? "old.bin" : "", "new.bin");
        }

        private static MemoryStream Copy(byte[] content)
        {
            var copy = new MemoryStream();
            copy.Write(content, 0, content.Length);
            copy.Position = 0;
            return copy;
        }
    }
}
