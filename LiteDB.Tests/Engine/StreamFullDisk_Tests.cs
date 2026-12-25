using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Regressions;
using Xunit;
using static LiteDB.Constants;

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
        private const int Spread = 4 * PAGE_SIZE; // index nodes have random heights, so equal inserts differ in length

        /// <summary>The first open of a file of LiteDB 5.0.21 rebuilds indexes and needs one page more.</summary>
        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 0)]
        [InlineData(false, 65536)]
        [InlineData(true, 65536)]
        [InlineData(false, 0, true)]
        [InlineData(false, 65536, true)]
        public void Upgrade_of_a_5_0_21_file_can_be_repeated_after_a_full_disk(bool encrypted, int buffer, bool holes = false)
        {
            var original = ConvertedWalFiles.Entry("IndexMigration_5_0_21.zip", encrypted ? "encrypted.db" : "plain.db");
            var password = encrypted ? Password : null;
            using var control = new LimitedStream(original);
            string[] expected;
            using (var db = Open(control, password)) expected = Dump(db);
            control.Length.Should().BeGreaterThan(original.Length, "otherwise the upgrade needs no space");

            using var file = new LimitedStream(original);
            if (holes) file.LeaveOutZeros();
            var refused = 0;
            for (var space = file.Used; space <= control.Length; space += Step)
            {
                using var storage = new LimitedStream(file) { Space = space };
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
        [InlineData(false, 0, true)]
        [InlineData(true, 0, true)]
        public void A_commit_refused_by_a_full_disk_leaves_every_earlier_commit(bool encrypted, int buffer, bool late = false)
        {
            var password = encrypted ? Password : null;
            var original = Create(password);
            for (long space = original.Length; space < original.Length + 30 * Step; space += Step)
            {
                using var storage = new LimitedStream(original) { Space = space, Late = late };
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
                    storage.ToArray().Should().Equal(before, "a refused commit changes nothing");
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
            using var control = new LimitedStream(original);
            InsertAndClose(control);
            for (long space = original.Length; space <= control.Length; space += Step)
            {
                using var storage = new LimitedStream(original) { Space = space };
                InsertAndClose(storage);
                var rows = Reopened(storage, storage, password);
                if (space < control.Length - Spread || !rows.SequenceEqual(Expected(20)))
                    rows.Should().Equal(Expected(0), "{0} of {1} bytes were available", space, control.Length);
            }

            void InsertAndClose(Stream stream)
            {
                using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, Password = password }));
                for (var id = 1001; id <= 1020; id++) db.GetCollection("rows").Insert(Row(id));
            }
        }

        /// <summary>The space is written in parts of 1 MB.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_large_commit_refused_by_a_full_disk_leaves_every_earlier_commit(bool encrypted)
        {
            var password = encrypted ? Password : null;
            var original = Create(password);
            using var control = new LimitedStream(original);
            Insert(control).Should().BeNull();
            control.Length.Should().BeGreaterThan(original.Length + 2 * 1024 * 1024);

            var spaces = Enumerable.Range(0, 12).Select(x => original.Length + (control.Length - original.Length) * x / 12 / Step * Step)
                .Concat(new[] { control.Length - Spread }).ToArray();
            foreach (var space in spaces)
            {
                using var storage = new LimitedStream(original) { Space = space };
                Insert(storage).Should().BeAssignableTo<IOException>("{0} of {1} bytes were available", space, control.Length);
                storage.ToArray().Should().Equal(original);
                Reopened(storage, storage, password).Should().Equal(Expected(0), "{0} bytes were available", space);
            }

            Exception Insert(Stream stream)
            {
                using var db = Open(stream, password);
                return Record.Exception(() => { db.GetCollection("rows").Insert(Enumerable.Range(1001, 240).Select(Row)); });
            }
        }

        /// <summary>InitialSize sets the length only, so the pages inside a file can still need space.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_commit_into_a_hole_of_the_file_needs_its_space_first(bool late)
        {
            using var stream = new LimitedStream(Array.Empty<byte>());
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, InitialSize = 200 * PAGE_SIZE, CheckpointEachCommit = true })))
            {
                db.GetCollection("rows").EnsureIndex("name", "LOWER($.name)");
                db.GetCollection("rows").Insert(Enumerable.Range(1, 20).Select(Row));
            }
            var used = stream.Used;
            used.Should().BeLessThan(stream.Length);

            var refused = 0;
            for (var space = used; space < used + 12 * Step; space += Step)
            {
                using var storage = new LimitedStream(stream) { Space = space, Late = late };
                Exception failure;
                using (var db = Open(storage, null))
                    failure = Record.Exception(() => { db.GetCollection("rows").Insert(new[] { Row(1001), Row(1002) }); });
                if (failure != null)
                {
                    failure.Should().BeAssignableTo<IOException>();
                    storage.ToArray().Should().Equal(stream.ToArray());
                    refused++;
                }
                var rows = Enumerable.Range(1, 20).Concat(Enumerable.Range(1001, failure == null ? 2 : 0));
                Reopened(storage, storage, null).Should().Equal(Rows(rows), "{0} bytes were available", space);
            }
            refused.Should().BeInRange(2, 11);
        }

        /// <summary>A copy can leave out every block of zeros, also the empty half of a page with data.</summary>
        [Theory]
        [InlineData(0, 4096)]
        [InlineData(65536, 4096)]
        [InlineData(0, 1024)]
        [InlineData(65536, 1024)]
        public void A_commit_into_a_copy_with_holes_needs_its_space_first(int buffer, int block)
        {
            using var full = new LimitedStream(Create(null), block);
            using (var db = Open(full, null)) // leaves pages with a header and nothing else
            {
                db.GetCollection("dropped").Insert(Enumerable.Range(1, 60).Select(Row));
                db.DropCollection("dropped");
            }
            using var copy = new LimitedStream(full);
            copy.LeaveOutZeros();
            copy.Used.Should().BeLessThan(full.Used - 20 * Step);

            var refused = 0;
            for (var space = copy.Used; space < copy.Used + 20 * Step; space += block)
            {
                using var storage = new LimitedStream(copy) { Space = space };
                using var stream = Buffered(storage, buffer);
                Exception failure;
                using (var db = Open(stream, null))
                    failure = Record.Exception(() => { db.GetCollection("rows").Insert(Enumerable.Range(1001, 6).Select(Row)); });
                if (failure != null)
                {
                    failure.Should().BeAssignableTo<IOException>();
                    refused++;
                }
                Reopened(stream, storage, null).Should().Equal(Expected(failure == null ? 6 : 0), "{0} bytes were available", space);
            }
            refused.Should().BeGreaterThan(2);
        }

        /// <summary>
        /// Nothing grows, so nothing is synced first: a buffering stream has to say at once that it cannot fill a hole.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(65536)]
        public void An_update_in_a_copy_with_holes_needs_its_space_first(int buffer)
        {
            using var copy = new LimitedStream(Create(null));
            copy.LeaveOutZeros();
            var refused = 0;
            for (var id = 1; id <= 50; id++)
            {
                using var storage = new LimitedStream(copy) { Space = copy.Used };
                using var stream = Buffered(storage, buffer);
                var row = Row(id);
                row["pad"] = row["pad"].AsString.Replace('x', 'y');
                Exception failure;
                using (var db = Open(stream, null)) failure = Record.Exception(() => { db.GetCollection("rows").Update(row); });
                var rows = Enumerable.Range(1, 50).Select(x => x == id && failure == null ? row : Row(x));
                if (failure != null)
                {
                    failure.Should().BeAssignableTo<IOException>();
                    storage.ToArray().Should().Equal(copy.ToArray());
                    refused++;
                }
                Reopened(stream, storage, null).Should().Equal(Rows(rows), "document {0} was updated", id);
            }
            refused.Should().BeGreaterThan(0);
        }

        /// <summary>A memory stream over an array of the caller cannot grow, and the caller can go on with the array.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_memory_stream_that_cannot_grow_keeps_the_last_checkpoint(bool encrypted)
        {
            var password = encrypted ? Password : null;
            var original = Create(password);
            for (var spare = 0; spare < 8; spare++)
            {
                var bytes = new byte[original.Length + spare * PAGE_SIZE];
                original.CopyTo(bytes, 0);
                using (var stream = new MemoryStream(bytes))
                {
                    stream.SetLength(original.Length);
                    using var db = Open(stream, password, false);
                    db.GetCollection("rows").Insert(Enumerable.Range(1001, 10).Select(Row));
                }
                using var copy = new LimitedStream(bytes);
                copy.SetLength(original.Length);
                using var again = Open(copy, password);
                Dump(again).Should().Equal(Expected(0), "{0} pages were spare", spare);
            }
        }

        /// <summary>A checkpoint beside an open reader copies only a part, but needs the space for it as well.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_checkpoint_beside_a_reader_refused_by_a_full_disk_leaves_the_last_checkpoint(bool encrypted)
        {
            var password = encrypted ? Password : null;
            var original = Create(password);
            var refused = 0;
            for (var space = original.Length; space < original.Length + 12 * Step; space += Step)
            {
                using var storage = new LimitedStream(original) { Space = space };
                using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = storage, Password = password })))
                {
                    var rows = db.GetCollection("rows");
                    rows.Insert(new[] { Row(1001), Row(1002) });
                    using var reading = new ManualResetEventSlim();
                    using var done = new ManualResetEventSlim();
                    var reader = Task.Run(() =>
                    {
                        using var cursor = db.Execute("SELECT $ FROM rows");
                        cursor.Read();
                        reading.Set();
                        done.Wait(TimeSpan.FromSeconds(30));
                    });
                    reading.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                    rows.Insert(Row(1003));
                    if (Record.Exception(() => db.Checkpoint()) is Exception failure)
                    {
                        failure.Should().BeAssignableTo<IOException>();
                        storage.ToArray().Should().Equal(original);
                        refused++;
                    }
                    done.Set();
                    Record.Exception(() => reader.Wait(TimeSpan.FromSeconds(30)));
                    // The space stays short, so the close cannot repair anything either.
                }
                var kept = Reopened(storage, storage, password);
                var complete = new[] { 0, 2, 3 }.Any(saved => string.Join("\n", kept) == string.Join("\n", Expected(saved)));
                complete.Should().BeTrue("{0} bytes were available", space);
            }
            refused.Should().BeGreaterThan(2);
        }

        /// <summary>The caller can go on with its own temporary stream, while one of the engine is gone with it.</summary>
        [Fact]
        public void A_temporary_stream_of_the_caller_keeps_every_earlier_commit()
        {
            var original = Create(null);
            for (var space = original.Length; space < original.Length + 10 * Step; space += Step)
            {
                using var stream = new LimitedTempStream();
                stream.Write(original, 0, original.Length);
                stream.Space = space;
                var saved = 0;
                using (var db = Open(stream, null))
                {
                    var failure = Record.Exception(() =>
                    {
                        for (var id = 1001; id < 1100; id += 2, saved += 2) db.GetCollection("rows").Insert(new[] { Row(id), Row(id + 1) });
                    });
                    failure.Should().BeAssignableTo<IOException>();
                }
                stream.Space = long.MaxValue;
                using var again = Open(stream, null);
                Dump(again).Should().Equal(Expected(saved), "{0} bytes were available", space);
            }
        }

        /// <summary>
        /// Past its limit in memory the stream moves to a file. That must happen before the first page is
        /// overwritten. A folder that is missing refuses the file, as a disk without room for one more does.
        /// </summary>
        [Fact]
        public void A_temporary_stream_that_cannot_move_to_disk_keeps_every_earlier_commit()
        {
            var original = Create(null);
            for (var limit = original.Length; limit < original.Length + 12 * PAGE_SIZE; limit += PAGE_SIZE)
            {
                var folder = Path.Combine(Path.GetTempPath(), "litedb-" + Guid.NewGuid().ToString("N"));
                try
                {
                    using var stream = new TempStream(Path.Combine(folder, "data.db"), limit);
                    stream.Write(original, 0, original.Length);
                    var saved = 0;
                    using (var db = Open(stream, null))
                    {
                        var failure = Record.Exception(() =>
                        {
                            // More than one page behind the end, and pages with data before them.
                            for (var id = 1001; id < 1100; id += 6, saved += 6) db.GetCollection("rows").Insert(Enumerable.Range(id, 6).Select(Row));
                        });
                        failure.Should().BeAssignableTo<IOException>();
                    }
                    Directory.CreateDirectory(folder);
                    using (var db = Open(stream, null))
                    {
                        Dump(db).Should().Equal(Expected(saved), "the limit was {0}", limit);
                        db.GetCollection("later").Insert(Enumerable.Range(1, 20).Select(Row));
                    }
                    stream.InDisk.Should().BeTrue();
                }
                finally
                {
                    if (Directory.Exists(folder)) Directory.Delete(folder, true);
                }
            }
        }

        /// <summary>The stream was empty, and part of a first page is no database.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_creation_refused_by_a_full_disk_leaves_an_empty_stream(bool encrypted)
        {
            var password = encrypted ? Password : null;
            var needed = encrypted ? 4 : 2; // half pages: the header, and the salt before it
            for (var blocks = 0; blocks < needed; blocks++)
            {
                using var storage = new LimitedStream(Array.Empty<byte>()) { Space = blocks * Step };
                Record.Exception(() => Open(storage, password)).Should().BeAssignableTo<IOException>();
                storage.Length.Should().Be(0);
                Reopened(storage, storage, "another password").Should().BeEmpty();
            }
        }

        /// <summary>A creation that ended after part of its salt page can be resumed, also after a full disk.</summary>
        [Theory]
        [InlineData(17)]
        [InlineData(64)]
        [InlineData(PAGE_SIZE)]
        public void A_resumed_creation_refused_by_a_full_disk_can_be_repeated(int length)
        {
            using var created = new LimitedStream(Array.Empty<byte>());
            Open(created, Password).Dispose();
            var part = created.ToArray().Take(length).ToArray();
            for (var blocks = 1; blocks < 4; blocks++)
            {
                using var storage = new LimitedStream(part) { Space = blocks * Step };
                Record.Exception(() => Open(storage, Password)).Should().BeAssignableTo<IOException>();
                storage.Length.Should().Be(length);
                Reopened(storage, storage, Password).Should().BeEmpty();
            }
        }

        [Fact]
        public void An_encrypted_creation_that_ends_after_any_write_can_be_resumed()
        {
            using var storage = new SnapshotStream();
            Open(storage, Password).Dispose();
            storage.AfterWrites.Count.Should().BeGreaterThan(3);
            foreach (var bytes in storage.AfterWrites)
            {
                using var stream = new LimitedStream(bytes);
                Reopened(stream, stream, Password).Should().BeEmpty("the creation ended after {0} bytes", bytes.Length);
            }
        }

        private sealed class SnapshotStream : MemoryStream
        {
            internal readonly List<byte[]> AfterWrites = new List<byte[]>();

            public override void Write(byte[] buffer, int offset, int count)
            {
                base.Write(buffer, offset, count);
                AfterWrites.Add(this.ToArray());
            }

            public override void WriteByte(byte value) => this.Write(new[] { value }, 0, 1);
        }

        /// <summary>With a password, a file of one page counts as one that has only its salt so far.</summary>
        [Fact]
        public void A_wrong_open_of_a_new_database_changes_nothing()
        {
            using var stream = new LimitedStream(Array.Empty<byte>());
            Open(stream, null).Dispose();
            var original = stream.ToArray();
            original.Length.Should().Be(PAGE_SIZE);
            Record.Exception(() => Open(stream, Password)).Should().BeOfType<LiteException>();
            stream.ToArray().Should().Equal(original);
        }

        [Fact]
        public void An_empty_file_stream_without_write_access_is_refused_as_before()
        {
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, Array.Empty<byte>());
            using var stream = new FileStream(file.Filename, FileMode.Open, FileAccess.Read);
            Record.Exception(() => new LiteDatabase(stream)).Should().BeOfType<NotSupportedException>();
        }

        [Fact]
        public void A_creation_with_refused_settings_leaves_an_empty_stream()
        {
            using var stream = new MemoryStream();
            Record.Exception(() => new LiteEngine(new EngineSettings { DataStream = stream, Password = Password, InitialSize = 10 * PAGE_SIZE }))
                .Should().BeOfType<LiteException>();
            stream.Length.Should().Be(0);
        }

        /// <summary>Every write to /dev/full fails like on a full disk. A held byte would fail again in Dispose.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(65536)]
        public void A_refused_reservation_leaves_nothing_in_a_file_stream(int buffer)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
            var stream = new FileStream("/dev/full", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, buffer);
            using (var caller = new ConcurrentStream(stream, true, true, new HeldWrites(FileOrigin.Data)))
                Record.Exception(() => caller.Reserve(new long[] { 0 })).Should().BeAssignableTo<IOException>();
            Record.Exception(() => stream.Dispose()).Should().BeNull();
        }

        [Fact]
        public void A_temporary_stream_that_could_not_be_copied_to_disk_can_try_again()
        {
            using var file = new TempFile();
            using var stream = new TempStream(file.Filename, PAGE_SIZE);
            typeof(TempStream).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(stream, new RefusedCopy());
            stream.Write(new byte[] { 1, 2, 3 }, 0, 3);
            Record.Exception(() => stream.Position = 2 * PAGE_SIZE).Should().BeAssignableTo<IOException>();
            File.Exists(file.Filename).Should().BeFalse();
            stream.Position.Should().Be(3);
            stream.Position = 2 * PAGE_SIZE;
            stream.InDisk.Should().BeTrue();
            stream.Position = 0;
            var bytes = new byte[4];
            stream.Read(bytes, 0, 4).Should().Be(3);
            bytes.Should().Equal(1, 2, 3, 0);
        }

        private sealed class RefusedCopy : MemoryStream
        {
            private bool _refused;

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_refused) return base.Read(buffer, offset, count);
                _refused = true;
                throw new IOException("No space left on device");
            }
        }

        /// <summary>A new length alone, or its last byte, leaves a hole that takes no space yet.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(65536)]
        public void Reserved_pages_of_a_file_take_space_on_the_disk(int buffer)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
            const int pages = 300;
            using var file = new TempFile();
            using var stream = new FileStream(file.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite, buffer);
            stream.SetLength(100 * PAGE_SIZE);
            using (var caller = new ConcurrentStream(stream, true, true, new HeldWrites(FileOrigin.Data)))
                caller.Reserve(Enumerable.Range(0, pages).Select(x => (long)x * PAGE_SIZE).ToArray());

            stream.Length.Should().Be(pages * PAGE_SIZE);
            var start = new ProcessStartInfo("stat", "-c %b " + file.Filename) { RedirectStandardOutput = true, UseShellExecute = false };
            using var stat = Process.Start(start);
            var blocks = long.Parse(stat.StandardOutput.ReadToEnd());
            stat.WaitForExit();
            (blocks * 512).Should().BeGreaterThanOrEqualTo(pages * PAGE_SIZE);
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
        private static LiteDatabase Open(Stream stream, string password, bool eachCommit = true) => password == null
            ? new LiteDatabase(stream)
            : new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, Password = password, CheckpointEachCommit = eachCommit }));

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

        private static string[] Rows(IEnumerable<int> ids) => Rows(ids.Select(Row));

        private static string[] Rows(IEnumerable<BsonDocument> rows)
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.GetCollection("rows").EnsureIndex("name", "LOWER($.name)");
            db.GetCollection("rows").Insert(rows);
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

        private sealed class LimitedTempStream : TempStream
        {
            internal long Space = long.MaxValue;

            public override void Write(byte[] buffer, int offset, int count)
            {
                var fits = (int)Math.Max(0, Math.Min(count, Space - this.Position));
                base.Write(buffer, offset, fits);
                if (fits < count) throw new IOException("No space left on device");
            }
        }

        /// <summary>
        /// A file on a disk with room for a number of bytes, in blocks as a file system takes them: a new length
        /// takes none. A write that does not fit writes what fits and fails; with Late it is only refused by the
        /// sync, and only by one to the device, as on some network file systems.
        /// </summary>
        private sealed class LimitedStream : Stream, IDurableStream
        {
            private readonly MemoryStream _bytes = new MemoryStream();
            private readonly HashSet<long> _blocks = new HashSet<long>();
            private readonly int _block;
            internal long Space = long.MaxValue;
            internal bool Late;

            internal LimitedStream(byte[] bytes, int block = Step)
            {
                _block = block;
                this.Write(bytes, 0, bytes.Length);
                _bytes.Position = 0;
            }

            internal LimitedStream(LimitedStream other) : this(other.ToArray(), other._block)
            {
                _blocks.IntersectWith(other._blocks);
            }

            internal void LeaveOutZeros()
            {
                var bytes = this.ToArray();
                _blocks.RemoveWhere(x => bytes.Skip((int)x * _block).Take(_block).All(value => value == 0));
            }

            internal long Used => (long)_blocks.Count * _block;
            internal byte[] ToArray() => _bytes.ToArray();
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => true;
            public override long Length => _bytes.Length;
            public override long Position { get => _bytes.Position; set => _bytes.Position = value; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _bytes.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => _bytes.Seek(offset, origin);

            public void FlushToDisk()
            {
                if (this.Used > Space) throw new IOException("No space left on device");
            }

            public override void SetLength(long value)
            {
                _bytes.SetLength(value);
                _blocks.RemoveWhere(x => x * _block >= value);
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                while (count > 0)
                {
                    var block = _bytes.Position / _block;
                    if (!_blocks.Contains(block))
                    {
                        if (!Late && this.Used + _block > Space) throw new IOException("No space left on device");
                        _blocks.Add(block);
                    }
                    var part = (int)Math.Min(count, (block + 1) * _block - _bytes.Position);
                    _bytes.Write(buffer, offset, part);
                    offset += part;
                    count -= part;
                }
            }

            // BufferedStream disposes its stream; the test still reads what reached the disk.
            protected override void Dispose(bool disposing) { }
        }
    }
}
