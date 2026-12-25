using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Checkpoints beside a reader use slots of the log again, so the log needs the newest header.
    public partial class ForeignWal_Tests
    {
        /// <summary>Value 7 beside a log with reclaimed slots, and data files from before the checkpoints.</summary>
        private static (byte[] Empty, byte[] Older, byte[] Data, byte[] Wal) Reclaimed(string password)
        {
            using var files = new Pair(password);
            using var db = files.Database("direct");
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            var empty = Pair.Read(files.Filename);
            Write(db, 1);
            byte[] older;
            void Checkpoints(int from, int to)
            {
                using var reader = db.GetCollection("docs").FindAll().GetEnumerator();
                reader.MoveNext();
                Task.Run(() =>
                {
                    for (var value = from; value <= to; value++) { Write(db, value); db.Checkpoint(); }
                }).GetAwaiter().GetResult();
            }
            Checkpoints(2, 4);
            older = Pair.Read(files.Filename);
            Checkpoints(5, 6);
            Write(db, 7);
            var data = Pair.Read(files.Filename);
            return (empty, older, data, Pair.Read(files.LogName));
        }

        [Theory]
        [MemberData(nameof(Opens))]
        public void Older_copy_beside_a_log_with_reclaimed_slots_is_refused(string password, string connection)
        {
            var (empty, older, data, wal) = Reclaimed(password);
            using var files = new Pair(password);
            foreach (var copy in new[] { empty, older })
            {
                files.Install(copy, wal);
                files.RefusesTwice(connection);
                files.Open(connection).Message.Should().Contain("its data file is an older copy than its log");
            }
            files.Install(data, wal);
            files.Values(connection).Should().Equal(Enumerable.Repeat(7, Documents), "the log's own data file still replays it");
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Log_of_another_generation_beside_a_header_that_needs_its_own_log_is_named(string password)
        {
            // The data file has all commits of the older log, but it also needs commits of its own one.
            using var files = new Pair(password);
            byte[] data, older;
            using (var db = files.Database("direct"))
            {
                db.CheckpointSize = 0;
                void Other(int value) => db.GetCollection("other").Upsert(new BsonDocument { ["_id"] = 1, ["value"] = value });
                Write(db, 0);
                Other(0);
                db.Checkpoint();
                Write(db, 1);
                older = Pair.Read(files.LogName);
                db.Checkpoint();
                Other(1);
                using var reader = db.GetCollection("docs").FindAll().GetEnumerator();
                reader.MoveNext();
                Task.Run(() =>
                {
                    for (var value = 2; value <= 4; value++) { Other(value); db.Checkpoint(); }
                }).GetAwaiter().GetResult();
                data = Pair.Read(files.Filename);
            }
            files.Install(data, older);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain("its data file continues in its own log").And.Contain("test-log.db").And.NotContain("would delete");
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Every_crash_of_a_checkpoint_that_reclaims_slots_opens(string password)
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, password, 4));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            Write(db, 1);
            using var reader = db.GetCollection("docs").FindAll().GetEnumerator();
            reader.MoveNext();
            var images = Record(data, log, () => Task.Run(() =>
            {
                for (var value = 2; value <= 3; value++) { Write(db, value); db.Checkpoint(); }
            }).GetAwaiter().GetResult());
            using var files = new Pair(password);
            var step = Math.Max(1, images.Count / 60);
            var last = 1;
            for (var i = 0; i < images.Count; i += step)
            {
                files.Install(images[i].Data, images[i].Wal);
                var values = files.Values("direct").Distinct().ToArray();
                values.Should().ContainSingle("image {0}", i).Which.Should().BeGreaterOrEqualTo(last);
                last = values[0];
            }
            last.Should().BeGreaterThan(1);
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void First_commit_after_an_interrupted_creation_waits_for_the_header(string password)
        {
            // The process that created the data file was killed before its sync. The frames of the next one
            // must not reach the device first: without its header, the log is refused.
            using var data = new DurableRecorder();
            using (new LiteDatabase(new LiteEngine(Settings(data, new MemoryStream(), password, 4)))) { }
            data.Synced = 0;
            using var log = new RecordingStream();
            var frames = 0;
            log.Changed = () =>
            {
                if (log.Length <= Preamble(password)) return;
                frames++;
                data.Synced.Should().BeGreaterThan(0, "the header has to be on the device first");
            };
            using var db = new LiteDatabase(new LiteEngine(Settings(data, log, password, 4)));
            data.Synced = 0;
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            frames.Should().BeGreaterThan(0);
        }

        private sealed class DurableRecorder : MemoryStream, IDurableStream
        {
            internal int Synced;
            public void FlushToDisk() => this.Synced++;
        }
    }
}
