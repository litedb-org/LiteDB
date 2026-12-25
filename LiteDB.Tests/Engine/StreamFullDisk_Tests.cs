using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Regressions;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A database over a caller's stream without a log stream keeps its log in memory. A checkpoint that ran out
    /// of space after it had overwritten some pages left old and new pages mixed, and nothing could repeat it:
    /// the file could never be opened again. Now a full disk fails before the first page is overwritten.
    /// </summary>
    [Trait("Category", "IoSafety")]
    public class StreamFullDisk_Tests
    {
        private const string Password = "migration-power-loss";
        private const int Step = 4096; // half a page: a write can also end in the middle of one

        /// <summary>The first open of a file of LiteDB 5.0.21 rebuilds indexes and needs one page more.</summary>
        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 0)]
        [InlineData(false, 65536)]
        [InlineData(true, 65536)]
        public void Upgrade_of_a_5_0_21_file_can_be_repeated_after_a_full_disk(bool encrypted, int buffer)
        {
            var original = ConvertedWalFiles.Entry("IndexMigration_5_0_21.zip", encrypted ? "encrypted.db" : "plain.db");
            var password = encrypted ? Password : null;
            using var control = new LimitedStream(original);
            string[] expected;
            using (var db = Open(control, password)) expected = Dump(db);
            control.Length.Should().BeGreaterThan(original.Length, "otherwise the upgrade needs no space");

            var refused = 0;
            for (long space = original.Length; space <= control.Length; space += Step)
            {
                using var storage = new LimitedStream(original) { Space = space };
                using var stream = Buffered(storage, buffer);
                var failure = Record.Exception(() => Open(stream, password).Dispose());
                if (failure != null)
                {
                    failure.Should().BeAssignableTo<IOException>();
                    refused++;
                }
                Reopened(stream, storage, password).Should().Equal(expected, "{0} of {1} bytes were available", space, control.Length);
            }
            refused.Should().BeGreaterThan(0);
        }

        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 0)]
        [InlineData(false, 65536)]
        [InlineData(true, 65536)]
        public void A_commit_refused_by_a_full_disk_leaves_every_earlier_commit(bool encrypted, int buffer)
        {
            var password = encrypted ? Password : null;
            var original = Create(password);
            for (long space = original.Length; space < original.Length + 30 * Step; space += Step)
            {
                using var storage = new LimitedStream(original) { Space = space };
                using var stream = Buffered(storage, buffer);
                var saved = 0;
                byte[] before = null;
                using (var db = Open(stream, password))
                {
                    var failure = Record.Exception(() =>
                    {
                        // Each commit changes pages of the file first and then adds new ones.
                        for (var id = 1001; id < 1100; id += 2)
                        {
                            before = storage.ToArray();
                            db.GetCollection("rows").Insert(new[] { Row(id), Row(id + 1) });
                            saved += 2;
                        }
                    });
                    failure.Should().BeAssignableTo<IOException>();
                }
                if (buffer == 0)
                    storage.ToArray().Take(before.Length).Should().Equal(before, "a refused commit overwrites nothing");
                Reopened(stream, storage, password).Should().Equal(Expected(saved), "{0} bytes were available", space);
            }
        }

        /// <summary>Without a checkpoint per commit (EngineSettings) the close writes everything, and reports nothing.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_close_refused_by_a_full_disk_leaves_the_last_checkpoint(bool encrypted)
        {
            var password = encrypted ? Password : null;
            var original = Create(password);
            for (long space = original.Length; space < original.Length + 20 * Step; space += Step)
            {
                using var storage = new LimitedStream(original) { Space = space };
                using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = storage, Password = password })))
                    for (var id = 1001; id <= 1020; id++) db.GetCollection("rows").Insert(Row(id));
                Reopened(storage, storage, password).Should().Equal(Expected(0), "{0} bytes were available", space);
            }
        }

        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 0)]
        [InlineData(false, 65536)]
        [InlineData(true, 65536)]
        public void A_file_stream_gets_its_space_without_losing_a_write(bool encrypted, int buffer)
        {
            var password = encrypted ? Password : null;
            using var file = new TempFile();
            using (var stream = new FileStream(file.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, Math.Max(buffer, 1)))
            {
                using (var db = Open(stream, password))
                {
                    db.GetCollection("rows").EnsureIndex("name", "LOWER($.name)");
                    for (var id = 1; id <= 60; id++) db.GetCollection("rows").Insert(Row(id));
                }
                using (var db = Open(stream, password)) Dump(db).Should().Equal(Rows(Enumerable.Range(1, 60)));
            }
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password }))
                Dump(db).Should().Equal(Rows(Enumerable.Range(1, 60)));
        }

        // Space was freed. The caller's stream goes on, and so does a new stream over what reached the storage.
        private static string[] Reopened(Stream stream, LimitedStream storage, string password)
        {
            using var copy = new LimitedStream(storage.ToArray());
            string[] fromCopy, again;
            using (var db = Open(copy, password)) fromCopy = Dump(db);
            storage.Space = long.MaxValue;
            using (var db = Open(stream, password))
            {
                again = Dump(db);
                db.GetCollection("later").Insert(new BsonDocument { ["_id"] = 1, ["pad"] = new string('z', 30000) });
            }
            stream.Flush();
            using (var last = new LimitedStream(storage.ToArray()))
            using (var db = Open(last, password))
            {
                db.GetCollection("later").Count().Should().Be(1);
                db.DropCollection("later").Should().BeTrue();
                Dump(db).Should().Equal(again);
            }
            fromCopy.Should().Equal(again);
            return again;
        }

        /// <summary>As new LiteDatabase(stream) opens it, which takes no password.</summary>
        private static LiteDatabase Open(Stream stream, string password) => password == null
            ? new LiteDatabase(stream)
            : new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, Password = password, CheckpointEachCommit = true }));

        private static byte[] Create(string password)
        {
            using var stream = new LimitedStream(Array.Empty<byte>());
            using (var db = Open(stream, password))
            {
                db.GetCollection("rows").EnsureIndex("name", "LOWER($.name)");
                db.GetCollection("rows").Insert(Enumerable.Range(1, 50).Select(Row));
            }
            return stream.ToArray();
        }

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["name"] = "Name " + id % 9, ["pad"] = new string('x', id % 2 == 1 ? 10 : 20000 + id) };

        private static string[] Expected(int saved) => Rows(Enumerable.Range(1, 50).Concat(Enumerable.Range(1001, saved)));

        private static string[] Rows(IEnumerable<int> ids)
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.GetCollection("rows").EnsureIndex("name", "LOWER($.name)");
            db.GetCollection("rows").Insert(ids.Select(Row));
            return Dump(db);
        }

        /// <summary>Every document, and for every index the documents that a walk over it finds, in key order.</summary>
        private static string[] Dump(LiteDatabase db)
        {
            var lines = new List<string>();
            foreach (var name in db.GetCollectionNames().OrderBy(x => x, StringComparer.Ordinal))
            {
                var collection = db.GetCollection(name);
                lines.AddRange(collection.FindAll().ToArray().Select(x => name + ":" + JsonSerializer.Serialize(x)).OrderBy(x => x, StringComparer.Ordinal));
                foreach (var index in db.GetCollection("$indexes").Find(Query.EQ("collection", name)).ToArray().OrderBy(x => x["name"].AsString, StringComparer.Ordinal))
                {
                    var ids = collection.Find(Query.All(index["name"].AsString)).Select(x => x["_id"].ToString()).ToArray();
                    lines.Add(name + "/" + index["name"].AsString + "/" + index["expression"].AsString + "/" + index["unique"] + ":" +
                        string.Join(",", ids.OrderBy(x => x, StringComparer.Ordinal)));
                }
            }
            return lines.ToArray();
        }

        private static Stream Buffered(LimitedStream storage, int size) => size == 0 ? storage : (Stream)new BufferedStream(storage, size);

        /// <summary>A disk with room for a number of bytes. A write that does not fit writes what fits and fails.</summary>
        private sealed class LimitedStream : Stream
        {
            private readonly MemoryStream _bytes = new MemoryStream();
            internal long Space = long.MaxValue;

            internal LimitedStream(byte[] bytes)
            {
                _bytes.Write(bytes, 0, bytes.Length);
                _bytes.Position = 0;
            }

            internal byte[] ToArray() => _bytes.ToArray();
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => true;
            public override long Length => _bytes.Length;
            public override long Position { get => _bytes.Position; set => _bytes.Position = value; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _bytes.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => _bytes.Seek(offset, origin);
            public override void SetLength(long value) => _bytes.SetLength(value); // sparse: takes no space

            public override void Write(byte[] buffer, int offset, int count)
            {
                var fits = (int)Math.Max(0, Math.Min(count, Space - _bytes.Position));
                _bytes.Write(buffer, offset, fits);
                if (fits < count) throw new IOException("No space left on device");
            }

            // BufferedStream disposes its stream; the test still reads what reached the disk.
            protected override void Dispose(bool disposing) { }
        }
    }
}
