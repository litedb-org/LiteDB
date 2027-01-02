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
    /// OpenWrite replaces the content and the record of a stored file together when the stream is flushed or
    /// disposed. Whatever goes wrong before or during that leaves the stored file as it was.
    /// </summary>
    public class StorageReplacement_Tests
    {
        private const int Chunk = LiteFileStream<string>.MAX_CHUNK_SIZE;

        private static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 31 + i / 251 + seed)).ToArray();

        private static void Store(ILiteStorage<string> storage, string name, byte[] content, BsonDocument metadata = null)
        {
            using var writer = storage.OpenWrite("file", name, metadata);
            for (var i = 0; i < content.Length; i += 50_000) writer.Write(content, i, Math.Min(50_000, content.Length - i));
        }

        private static void Verify(ILiteDatabase db, string name, byte[] content, bool noLeftovers = true)
        {
            var read = new MemoryStream();
            db.FileStorage.Download("file", read).Filename.Should().Be(name);
            read.ToArray().Should().Equal(content);
            if (!noLeftovers) return;
            var chunks = db.GetCollection("_chunks").FindAll().ToArray();
            chunks.Select(x => x["_id"]["n"].AsInt32).Should().Equal(Enumerable.Range(0, db.FileStorage.FindById("file").Chunks));
            chunks.All(x => x.Keys.Count == 2).Should().BeTrue( "a stored chunk has the fields of released versions");
        }

        public static IEnumerable<object[]> Modes() => new[]
        {
            new object[] { ConnectionType.Direct, null }, new object[] { ConnectionType.Direct, "secret" },
            new object[] { ConnectionType.Shared, null }, new object[] { ConnectionType.Shared, "secret" }
        };

        [Theory]
        [MemberData(nameof(Modes))]
        public void Replacement_appears_as_a_whole(ConnectionType connection, string password)
        {
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Connection = connection, Password = password };
            var lengths = new[] { 0, 1, Chunk - 1, Chunk, Chunk + 1, 3 * Chunk + 7 };
            using (var db = new LiteDatabase(settings))
            {
                foreach (var oldLength in lengths)
                {
                    foreach (var newLength in lengths)
                    {
                        db.FileStorage.Delete("file");
                        Store(db.FileStorage, "old.bin", Bytes(oldLength, 1));
                        Verify(db, "old.bin", Bytes(oldLength, 1));
                        var content = Bytes(newLength, 2);
                        using (var writer = db.FileStorage.OpenWrite("file", "new.bin"))
                        {
                            writer.Write(content, 0, content.Length);
                            Verify(db, "old.bin", Bytes(oldLength, 1), noLeftovers: false);
                        }
                        Verify(db, "new.bin", content);
                    }
                }
            }
            using var reopened = new LiteDatabase(settings);
            Verify(reopened, "new.bin", Bytes(lengths.Last(), 2));
        }

        public static IEnumerable<object[]> RefusedMetadata() =>
            from kind in new[] { "null character", "local time", "serializer", "late" }
            from transaction in new[] { false, true }
            from length in new[] { 10, 2 * Chunk + 5 }
            select new object[] { kind, transaction, length };

        [Theory]
        [MemberData(nameof(RefusedMetadata))]
        public void A_refused_record_keeps_the_old_file(string kind, bool transaction, int length)
        {
            var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(1), "test", "test", "test summer", new[]
            {
                TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2000, 1, 1), new DateTime(2100, 1, 1), TimeSpan.FromHours(1),
                    TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 25),
                    TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 25))
            });
            var refuse = false;
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            if (kind == "serializer")
            {
                mapper.RegisterType<LiteFileInfo<string>>(
                    info => refuse ? throw new InvalidOperationException("serializer") : ordinary.ToDocument(info),
                    value => ordinary.ToObject<LiteFileInfo<string>>(value.AsDocument));
            }
            using var file = new TempFile();
            var old = Bytes(2 * Chunk + 100, 1);
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, RejectInvalidLocalTime = true, LocalTimeZone = zone }))
            using (var db = new LiteDatabase(engine, mapper, disposeOnClose: false))
            {
                db.FileStorage.Upload("file", "old.bin", new MemoryStream(old));
                var metadata = kind == "null character" ? new BsonDocument { ["a\0b"] = 1 } :
                    kind == "local time" ? new BsonDocument { ["time"] = new DateTime(2026, 3, 25, 2, 30, 0, DateTimeKind.Local) } :
                    new BsonDocument { ["good"] = 1 };
                if (transaction) db.BeginTrans();

                var writer = db.FileStorage.OpenWrite("file", "new.bin", metadata);
                writer.Write(Bytes(length, 2), 0, length);
                refuse = true;
                if (kind == "late") writer.FileInfo.Metadata["a\0b"] = 1;
                Action dispose = () => writer.Dispose();

                dispose.Should().Throw<Exception>();
                refuse = false;
                dispose.Should().NotThrow("the failure was reported and nothing incomplete may be stored later");
                Action flush = () => writer.Flush();
                flush.Should().Throw<Exception>();
                if (transaction) db.Rollback().Should().Be(kind == "serializer", "a refused write ends the transaction, and a serializer runs before the first write");
                Verify(db, "old.bin", old);
                db.FileStorage.FindById("file").Metadata.Count.Should().Be(0);
            }
            using var reopened = new LiteDatabase(new ConnectionString { Filename = file.Filename }, ordinary);
            Verify(reopened, "old.bin", old);
            Store(reopened.FileStorage, "new.bin", Bytes(length, 2));
            Verify(reopened, "new.bin", Bytes(length, 2));
        }

        [Fact]
        public void An_ended_process_or_an_abandoned_writer_leaves_the_old_file()
        {
            using var file = new TempFile();
            var old = Bytes(2 * Chunk + 100, 1);
            using (var db = new LiteDatabase(file.Filename))
            {
                db.FileStorage.Upload("file", "old.bin", new MemoryStream(old));
                var writer = db.FileStorage.OpenWrite("file", "new.bin");
                writer.Write(Bytes(3 * Chunk, 2), 0, 3 * Chunk);
            }
            using (var db = new LiteDatabase(file.Filename))
            {
                Verify(db, "old.bin", old, noLeftovers: false);
                db.GetCollection("_chunks").Count().Should().Be(3 + 3 + 1, "the abandoned content and the marker of its writer are still there");
                Store(db.FileStorage, "new.bin", Bytes(10, 3));
                Verify(db, "new.bin", Bytes(10, 3));

                var writer = db.FileStorage.OpenWrite("file", "newer.bin");
                writer.Write(Bytes(3 * Chunk, 2), 0, 3 * Chunk);
                db.FileStorage.Delete("file").Should().BeTrue();
                db.GetCollection("_chunks").Count().Should().Be(0);
                Action dispose = () => writer.Dispose();
                dispose.Should().Throw<LiteException>("its content was deleted");
                db.FileStorage.Exists("file").Should().BeFalse();
            }
        }

        [Fact]
        public void A_storage_failure_at_any_write_leaves_the_old_or_the_new_file()
        {
            var old = Bytes(2 * Chunk + 100, 1);
            var next = Bytes(2 * Chunk + 900, 2);
            var completed = false;
            var failures = 0;
            for (var failAt = 1; !completed; failAt += 23)
            {
                using var file = new TempFile();
                var acknowledged = false;
                var count = 0;
                var fired = false;
                using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, TransactionPageLimit = 4 }))
                using (var db = new LiteDatabase(engine, disposeOnClose: false))
                {
                    db.FileStorage.Upload("file", "old.bin", new MemoryStream(old));
                    engine.SimulateDiskWriteFail = _ =>
                    {
                        if (++count != failAt) return;
                        fired = true;
                        throw new IOException("disk");
                    };
                    try
                    {
                        Store(db.FileStorage, "new.bin", next);
                        acknowledged = true;
                    }
                    catch (Exception) when (fired) { failures++; }
                    engine.SimulateDiskWriteFail = null;
                    completed = !fired;
                }
                using var reopened = new LiteDatabase(file.Filename);
                if (reopened.FileStorage.FindById("file").Filename == "new.bin") Verify(reopened, "new.bin", next);
                else
                {
                    acknowledged.Should().BeFalse();
                    Verify(reopened, "old.bin", old, noLeftovers: false);
                }
            }
            failures.Should().BeGreaterThan(5);
        }

        [Fact]
        public void The_first_of_two_writers_never_stores_mixed_content()
        {
            using var db = new LiteDatabase(":memory:");
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(Bytes(2 * Chunk, 1)));
            var first = db.FileStorage.OpenWrite("file", "first.bin");
            first.Write(Bytes(Chunk, 2), 0, Chunk);
            var second = db.FileStorage.OpenWrite("file", "second.bin");
            second.Write(Bytes(Chunk, 3), 0, Chunk);

            Action dispose = () => first.Dispose();
            dispose.Should().Throw<LiteException>().WithMessage("*was not replaced*");
            Verify(db, "old.bin", Bytes(2 * Chunk, 1), noLeftovers: false);
            second.Dispose();
            Verify(db, "second.bin", Bytes(Chunk, 3));
        }

        [Fact]
        public void A_rolled_back_transaction_does_not_lose_chunks_of_an_open_writer_silently()
        {
            using var db = new LiteDatabase(":memory:");
            var old = Bytes(2 * Chunk, 1);
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(old));
            db.BeginTrans();
            var writer = db.FileStorage.OpenWrite("file", "new.bin");
            writer.Write(Bytes(Chunk, 2), 0, Chunk);
            db.Rollback().Should().BeTrue();
            writer.WriteByte(1);

            Action dispose = () => writer.Dispose();
            dispose.Should().Throw<LiteException>().WithMessage("*was not replaced*");
            Verify(db, "old.bin", old);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Replacement_in_a_transaction_follows_it(bool commit)
        {
            using var db = new LiteDatabase(":memory:");
            var old = Bytes(2 * Chunk, 1);
            var next = Bytes(Chunk + 5, 2);
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(old));
            db.BeginTrans();
            Store(db.FileStorage, "new.bin", next);
            Verify(db, "new.bin", next);
            (commit ? db.Commit() : db.Rollback()).Should().BeTrue();
            if (commit) Verify(db, "new.bin", next);
            else Verify(db, "old.bin", old);
        }

        [Fact]
        public void A_writer_can_be_disposed_while_the_thread_reads_a_query()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(Enumerable.Range(1, 500).Select(i => new BsonDocument { ["_id"] = i }));
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(Bytes(2 * Chunk, 1)));

            foreach (var row in rows.FindAll())
            {
                if (row["_id"].AsInt32 == 250) Store(db.FileStorage, "new.bin", Bytes(2 * Chunk, 2));
            }
            Verify(db, "new.bin", Bytes(2 * Chunk, 2));
        }

        [Fact]
        public void Content_written_after_a_flush_extends_the_flushed_file()
        {
            using var db = new LiteDatabase(":memory:");
            var content = Bytes(3 * Chunk, 2);
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(Bytes(2 * Chunk, 1)));
            using (var writer = db.FileStorage.OpenWrite("file", "new.bin"))
            {
                writer.Write(content, 0, Chunk + 10);
                writer.Flush();
                Verify(db, "new.bin", content.Take(Chunk + 10).ToArray(), noLeftovers: false);
                writer.Write(content, Chunk + 10, 2 * Chunk - 10);
                Verify(db, "new.bin", content.Take(Chunk + 10).ToArray(), noLeftovers: false);
            }
            Verify(db, "new.bin", content);
        }

        [Fact]
        public void A_reader_of_the_old_file_goes_on_until_the_replacement()
        {
            using var db = new LiteDatabase(":memory:");
            var old = Bytes(2 * Chunk, 1);
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(old));
            using var reader = db.FileStorage.OpenRead("file");
            var buffer = new byte[2 * Chunk];
            reader.Read(buffer, 0, 10).Should().Be(10);
            var writer = db.FileStorage.OpenWrite("file", "new.bin");
            writer.Write(Bytes(3 * Chunk, 2), 0, 3 * Chunk);
            var total = 10;
            for (int read; total < buffer.Length && (read = reader.Read(buffer, total, buffer.Length - total)) > 0; total += read) { }
            buffer.Should().Equal(old);
            writer.Dispose();
            Verify(db, "new.bin", Bytes(3 * Chunk, 2));
        }

        private static void RoundTrip<T>(ConnectionType connection, params T[] ids)
        {
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Connection = connection };
            using (var db = new LiteDatabase(settings))
            {
                var storage = db.GetStorage<T>();
                foreach (var id in ids)
                {
                    storage.Upload(id, "a.bin", new MemoryStream(new byte[] { 1 })).Id.Should().Be(id);
                    storage.Upload(id, "b.bin", new MemoryStream(new byte[] { 2, 3 }));
                    using (var writer = storage.OpenWrite(id, "c.bin")) writer.Write(new byte[] { 4, 5, 6 }, 0, 3);
                }
            }
            using (var db = new LiteDatabase(settings))
            {
                var storage = db.GetStorage<T>();
                // no BeEquivalentTo: it has no native code for these types in Native AOT
                var found = storage.FindAll().Select(x => x.Id).ToList();
                found.Count.Should().Be(ids.Length);
                new HashSet<T>(found).SetEquals(ids).Should().BeTrue();
                foreach (var id in ids)
                {
                    storage.Exists(id).Should().BeTrue();
                    storage.FindById(id).Id.Should().Be(id);
                    storage.SetMetadata(id, new BsonDocument { ["x"] = 1 }).Should().BeTrue();
                    var read = new MemoryStream();
                    storage.Download(id, read).Filename.Should().Be("c.bin");
                    read.ToArray().Should().Equal(4, 5, 6);
                }
                foreach (var id in ids) storage.Delete(id).Should().BeTrue();
                db.GetCollection("_files").Count().Should().Be(0);
                db.GetCollection("_chunks").Count().Should().Be(0);
            }
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void A_file_keeps_an_id_that_a_collection_would_generate(ConnectionType connection)
        {
            RoundTrip(connection, 0, 1, -1);
            RoundTrip(connection, 0L, 1L);
            RoundTrip(connection, Guid.Empty, Guid.NewGuid());
            RoundTrip(connection, ObjectId.Empty, ObjectId.NewObjectId());
            RoundTrip(connection, "0", "a");
        }
    }
}
