using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Engine
{
    public partial class StreamFullDisk_Tests
    {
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
    }
}
