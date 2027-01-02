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
        [Theory]
        [InlineData(null, "none")]
        [InlineData(null, "memory")]
        [InlineData(null, "temp")]
        [InlineData(Password, "none")]
        [InlineData(Password, "memory")]
        public void Without_a_log_that_is_kept_only_memory_is_rebuilt(string password, string kind)
        {
            // A checkpoint that fails could not be repeated, so nothing may be written.
            using var file = Growing(password);
            using var data = Failing(file);
            var before = data.ToArray();
            using (var lost = kind == "none" ? null : kind == "temp" ? new TempStream() : (Stream)new MemoryStream())
            using (var db = Open(data, lost, password))
            {
                Pending(db).Should().BeTrue();
                Matches(db).Should().Be(1);
            }
            data.ToArray().SequenceEqual(before).Should().BeTrue();

            using var log = new FailingStream();
            using (var db = Open(data, log, password))
            {
                Pending(db).Should().BeFalse();
                Matches(db).Should().Be(1);
            }
        }

        [Fact]
        public void A_file_stream_without_a_log_stream_keeps_its_contents()
        {
            using var file = Create();
            var before = Bytes(file.Filename);
            using (var stream = new FileStream(file.Filename, FileMode.Open, FileAccess.ReadWrite))
            using (var db = new LiteDatabase(stream))
            {
                Verify(db);
                Pending(db).Should().BeTrue();
            }
            Bytes(file.Filename).Should().Equal(before);

            // Nothing to rebuild: only the header gets the revision.
            using var plain = Create(computed: false);
            using (var stream = new FileStream(plain.Filename, FileMode.Open, FileAccess.ReadWrite))
            using (var db = new LiteDatabase(stream)) Pending(db).Should().BeFalse();
            Revision(plain.Filename).Should().Be(EnginePragmas.INDEX_ORDER_VERSION);
        }

        [Fact]
        public void A_file_with_a_log_in_memory_is_not_rebuilt()
        {
            using var file = Create();
            var before = Bytes(file.Filename);
            using (var log = new MemoryStream())
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = file.Filename, LogStream = log })))
            {
                Verify(db);
                Pending(db).Should().BeTrue();
            }
            Bytes(file.Filename).Should().Equal(before);
        }

        [Fact]
        public void The_migration_of_older_files_accepts_any_stream()
        {
            using var file = Create(storage: CompactStorageMode.Legacy);
            SetRevision(file.Filename, null, 0);
            using (var stream = new FileStream(file.Filename, FileMode.Open, FileAccess.ReadWrite))
            using (var db = new LiteDatabase(stream))
            {
                Verify(db);
                Pending(db).Should().BeFalse();
            }
            Revision(file.Filename).Should().Be(EnginePragmas.INDEX_ORDER_VERSION);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(Password)]
        public void A_refused_header_leaves_a_database_without_computed_indexes_open(string password)
        {
            using var file = Create(password, computed: false);
            CheckpointEveryCommit(file, password);
            using var data = Failing(file);
            data.WriteError = Windows ? 0x70 : 28;
            data.FailOnce = true;
            using (var db = Open(data, null, password))
            {
                Verify(db);
                Pending(db).Should().BeFalse("the log has it until the checkpoint of the close, which is refused");
            }
            data.Failures.Should().BeGreaterThan(0);
            using (var db = Open(data, null, password))
            {
                Verify(db);
                Pending(db).Should().BeFalse();
            }
        }

        [Fact]
        public void Memory_for_the_rebuild_is_asked_for_only_as_far_as_needed()
        {
            using var file = Growing(null);
            var bytes = File.ReadAllBytes(file.Filename);
            using var data = new MemoryStream(64 << 20);
            data.Write(bytes, 0, bytes.Length);
            using (var db = Open(data, null, null)) Pending(db).Should().BeFalse();
            data.Capacity.Should().Be(64 << 20);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(Password)]
        public void Memory_for_the_rebuild_is_there_before_the_commit(string password)
        {
            using var file = Growing(password);
            using var data = ChecksumTestFiles.Copy(File.ReadAllBytes(file.Filename));
            using var log = new FailingStream { WriteError = Windows ? 0x70 : 28 };
            var length = data.Length;
            using (var db = Open(data, log, password)) Pending(db).Should().BeTrue();
            data.Length.Should().Be(length);
            var reserved = data.Capacity;
            using (var db = Open(data, null, password)) Pending(db).Should().BeFalse();
            data.Length.Should().BeGreaterThan(length);
            data.Capacity.Should().Be(reserved);
        }

        [Theory]
        [InlineData(2)]
        [InlineData(20)]
        public void A_full_disk_at_the_checkpoint_keeps_the_committed_rebuild_in_the_log(int sparePages)
        {
            using var file = Growing(null);
            CheckpointEveryCommit(file, null);
            using var data = Failing(file);
            using var log = new FailingStream();
            data.Quota = data.Length + sparePages * Constants.PAGE_SIZE;
            using (var db = Open(data, log, null))
            {
                data.Failures.Should().BeGreaterThan(0);
                Matches(db).Should().Be(1);
            }
            data.Quota = long.MaxValue;
            using (var db = Open(data, log, null))
            {
                Pending(db).Should().BeFalse();
                Matches(db).Should().Be(1);
                db.GetCollection("rows").DeleteMany("$._id > 0").Should().Be(200);
            }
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
                Matches(db).Should().Be(1);
            }
            array.Take(before.Length).SequenceEqual(before).Should().BeTrue();

            using (var stream = ChecksumTestFiles.Copy(before))
            using (var db = Open(stream, null, password))
            {
                Pending(db).Should().BeFalse();
                Matches(db).Should().Be(1);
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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Only_a_rebuild_that_is_postponed_is_warned_about(bool committed)
        {
            var reason = "Refused " + Guid.NewGuid().ToString("n");
            using var file = Growing(null);
            CheckpointEveryCommit(file, null);
            using var data = Failing(file);
            using var log = new FailingStream { Reason = reason };
            data.Reason = reason;
            if (committed) data.Quota = data.Length + 2 * Constants.PAGE_SIZE;
            else log.WriteError = Windows ? 0x70 : 28;
            using var warned = new System.Threading.ManualResetEventSlim();
            using var listener = new Listener(m => { if (m != null && m.Contains(reason)) warned.Set(); });
            System.Diagnostics.Trace.Listeners.Add(listener);
            try
            {
                using var db = Open(data, log, null);
                (data.Failures + log.Failures).Should().BeGreaterThan(0);
                Pending(db).Should().Be(!committed);
                warned.Wait(committed ? 500 : 10000).Should().Be(!committed);
            }
            finally { System.Diagnostics.Trace.Listeners.Remove(listener); }
        }

        private sealed class Listener : System.Diagnostics.TraceListener
        {
            private readonly Action<string> _write;
            internal Listener(Action<string> write) => _write = write;
            public override void Write(string message) => _write(message);
            public override void WriteLine(string message) => _write(message);
        }

        private static int Matches(LiteDatabase db) =>
            db.GetCollection("rows").Count("MAP($.Names[*] => UPPER(@)) ANY = 'N7-20'");
    }
}
