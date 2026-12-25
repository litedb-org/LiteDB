using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using Xunit;
using static LiteDB.Tests.Engine.ComputedIndexStorageFailures;
using static LiteDB.Tests.Engine.OrderedIndexFixtures;

namespace LiteDB.Tests.Engine
{
    /// <summary>The rebuild of computed indexes in databases that the caller opens from streams (#3191).</summary>
    public class ComputedIndexMigrationStreams_Tests
    {
        [Fact]
        public void A_checkpoint_that_fails_without_a_log_stream_is_not_hidden()
        {
            // The log of this engine is in memory only, so opening again could not repeat the checkpoint.
            using var file = Create();
            using var data = Failing(file);
            data.WriteError = Windows ? 0x70 : 28;
            data.ErrorsBefore = data.Length; // the space for the rebuild is there, the checkpoint fails
            Action open = () => new LiteEngine(new EngineSettings { DataStream = data, CheckpointEachCommit = true }).Dispose();
            open.Should().Throw<IOException>();
        }

        [Theory]
        [InlineData(null, 0, true)]
        [InlineData(null, 2, true)]
        [InlineData(Password, 2, true)]
        [InlineData(null, 20, true)]
        [InlineData(null, 2, false)]
        public void A_disk_that_fills_up_does_not_keep_a_part_of_the_rebuild(string password, int sparePages, bool withoutLog)
        {
            using var file = Growing(password);
            using var data = Failing(file);
            using var log = withoutLog ? null : new FailingStream();
            var before = data.ToArray();
            data.Quota = before.Length + sparePages * Constants.PAGE_SIZE;
            using (var db = Open(data, log, password)) Pending(db).Should().BeTrue();
            data.Failures.Should().BeGreaterThan(0);
            data.ToArray().SequenceEqual(before).Should().BeTrue();

            data.Quota = long.MaxValue;
            using (var db = Open(data, log, password))
            {
                Pending(db).Should().BeFalse();
                db.GetCollection("rows").Count("MAP($.Names[*] => UPPER(@)) ANY = 'N7-20'").Should().Be(1);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Space_for_the_rebuild_is_asked_for_only_as_far_as_needed(bool roomy)
        {
            using var file = roomy ? Growing(null) : Create(computed: false);
            var bytes = File.ReadAllBytes(file.Filename);
            using var data = new MemoryStream(roomy ? 64 << 20 : bytes.Length);
            data.Write(bytes, 0, bytes.Length);
            var capacity = data.Capacity;
            using (var db = Open(data, null, null)) Pending(db).Should().BeFalse();
            data.Capacity.Should().Be(capacity);
        }

        [Fact]
        public void A_full_disk_at_the_checkpoint_keeps_the_committed_rebuild_in_the_log()
        {
            using var file = Create(count: 40);
            CheckpointEveryCommit(file, null);
            using var data = Failing(file);
            using var log = new FailingStream();
            data.WriteError = Windows ? 0x70 : 28;
            data.ErrorsBefore = data.Length; // the space for the rebuild is there, the checkpoint fails
            data.FailOnce = true;
            using var db = Open(data, log, null);
            data.Failures.Should().BeGreaterThan(0);
            Verify(db, 40);
            Pending(db).Should().BeFalse();
        }

        [Theory]
        [InlineData(null, 3 * Constants.PAGE_SIZE)]
        [InlineData(null, 4 * Constants.PAGE_SIZE)]
        [InlineData(null, 5 * Constants.PAGE_SIZE)]
        [InlineData(null, 12288)]
        [InlineData(null, 36864)]
        [InlineData(null, 2 * 8256)]
        [InlineData(Password, 4 * Constants.PAGE_SIZE)]
        [InlineData(Password, 28672)]
        public void A_log_stream_that_cannot_grow_postpones_the_rebuild(string password, int capacity)
        {
            using var file = Create(password, count: 40);
            using var data = Failing(file);
            using var log = new MemoryStream(new byte[capacity], 0, capacity, true, true);
            log.SetLength(0);
            using var db = Open(data, log, password);
            Verify(db, 40);
            Pending(db).Should().BeTrue();
        }

        [Theory]
        [InlineData(null, 0)]
        [InlineData(Password, 0)]
        [InlineData(null, Constants.PAGE_SIZE)]
        public void A_stream_that_cannot_grow_keeps_its_contents(string password, int spare)
        {
            using var file = Growing(password);
            var before = Bytes(file.Filename);
            var array = before.Concat(new byte[spare]).ToArray();
            using (var stream = new MemoryStream(array, 0, array.Length, true, true))
            {
                stream.SetLength(before.Length);
                using var db = Open(stream, null, password);
                Pending(db).Should().BeTrue();
                db.GetCollection("rows").Count("MAP($.Names[*] => UPPER(@)) ANY = 'N7-20'").Should().Be(1);
            }
            array.Take(before.Length).SequenceEqual(before).Should().BeTrue();

            using (var stream = ChecksumTestFiles.Copy(before))
            using (var db = Open(stream, null, password))
            {
                Pending(db).Should().BeFalse();
                db.GetCollection("rows").Count("MAP($.Names[*] => UPPER(@)) ANY = 'N7-20'").Should().Be(1);
            }
        }

        [Fact]
        public void A_stream_that_cannot_be_written_is_not_rebuilt()
        {
            using var file = Create();
            using var data = new MemoryStream(File.ReadAllBytes(file.Filename), false);
            using var log = new MemoryStream();
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log }));
            Verify(db);
            Pending(db).Should().BeTrue();
            log.Length.Should().Be(0);
        }
    }
}
