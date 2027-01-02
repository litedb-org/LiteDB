using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Engine
{
    public partial class StreamFullDisk_Tests
    {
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
    }
}
