using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    public partial class StreamFullDisk_Tests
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
                if (space < control.Length - Spread || !Enumerable.SequenceEqual(rows, Expected(20)))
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
    }
}
