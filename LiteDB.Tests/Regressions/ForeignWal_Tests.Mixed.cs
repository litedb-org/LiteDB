using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Logs that a power loss or damage left with frames of more than one generation, or with holes.
    public partial class ForeignWal_Tests
    {
        [Theory]
        [InlineData(null, 2)]
        [InlineData(null, 1)]
        [InlineData("wal-secret", 2)]
        public void Log_of_the_next_generation_beside_an_older_copy_is_kept(string password, int syncs)
        {
            // One checkpoint older: with 2 or 1 syncs the generation after it derives from its own.
            var images = CheckpointImages(password, syncs, out _, out var old);
            using var files = new Pair(password);
            foreach (var wal in new[] { images[0].Wal, images.Last(x => x.Wal.Length > Preamble(password)).Wal })
            {
                files.Install(old, wal);
                foreach (var connection in new[] { "direct", "shared", "read-only" }) files.RefusesTwice(connection);
            }
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData(null, false)]
        [InlineData("wal-secret", true)]
        [InlineData("wal-secret", false)]
        public void Damage_in_any_frame_does_not_make_the_log_of_a_newer_state_disposable(string password, bool footer)
        {
            var images = CheckpointImages(password, 4, out _, out var old);
            var wal = footer ? images.Last(x => x.Wal.Length > Preamble(password)).Wal : images[0].Wal;
            var frames = (wal.Length - Preamble(password) - (footer ? HeaderJournal.Size : 0)) / WalChecksum.FrameSize;
            using var files = new Pair(password);
            for (var frame = 0; frame < frames; frame++)
            {
                files.Install(old, Damage(wal, password, frame));
                files.RefusesTwice("direct");
            }
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData("wal-secret", false)]
        public void Unconfirmed_frames_over_a_stale_log_do_not_hide_its_commits(string password, bool footer)
        {
            var images = CheckpointImages(password, 4, out var final, out var old);
            var stale = images.Last(x => x.Wal.Length > Preamble(password)).Wal;
            using var files = new Pair(password);
            files.Install(final, new byte[0]);
            byte[] fresh;
            using (var db = files.Database("direct"))
            {
                db.CheckpointSize = 0;
                Write(db, 7);
                fresh = ConvertedWalFiles.Plaintext(Pair.Read(files.LogName), password);
            }
            // The first frame of the next transaction, which was never acknowledged.
            var mixed = ConvertedWalFiles.Rewrite(stale, password, bytes => Buffer.BlockCopy(fresh, 0, bytes, 0, WalChecksum.FrameSize));
            if (!footer) mixed = mixed.Take(mixed.Length - HeaderJournal.Size).ToArray();
            files.Install(old, mixed);
            files.RefusesTwice("direct");
            files.Install(final, mixed);
            files.Values("direct").Should().Equal(Final);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(PAGE_SIZE)]
        [InlineData(HeaderJournal.Size)]
        public void Torn_sectors_of_the_next_commit_in_an_obsolete_log(int half)
        {
            // Without durable commits the first writes of the next generation can tear the old log anywhere,
            // while the truncation before them was lost. Every commit in the old log was copied.
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, null, 4));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            for (var value = 1; value <= 5; value++) Write(db, value);
            db.BeginTrans();
            Write(db, 6);
            db.Rollback();
            var images = Record(data, log, () => db.Checkpoint());
            var final = data.ToArray();
            var stale = images.Last(x => Obsolete(x, null, final)).Wal;
            for (var value = 7; value <= 13; value++) Write(db, value);
            var next = log.ToArray();
            next.Length.Should().BeGreaterThan(stale.Length);
            var frames = (stale.Length - HeaderJournal.Size) / WalChecksum.FrameSize;
            using var files = new Pair(null);
            for (var frame = 0; frame < frames; frame++)
            {
                var torn = (byte[])stale.Clone();
                Tear(torn, next, frame * WalChecksum.FrameSize + 1024);
                if (half != 0) Tear(torn, next, stale.Length - half);
                files.Install(final, torn);
                files.Values("direct").Should().Equal(Final, "one sector in frame {0}", frame);
            }
        }

        private static void Tear(byte[] stale, byte[] next, int position)
        {
            const int sector = 512;
            position -= position % sector;
            Buffer.BlockCopy(next, position, stale, position, sector);
        }

        [Fact]
        public void Damage_in_a_middle_transaction_of_an_obsolete_log_is_cut()
        {
            // Transactions that write different pages: the damaged one is the last of its page, not of the log.
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, null, 4));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            void Put(string name, int value) => db.GetCollection(name).Upsert(new BsonDocument { ["_id"] = 1, ["value"] = value });
            db.CheckpointSize = 0;
            Put("a", 0);
            Put("b", 0);
            db.Checkpoint();
            Put("a", 1);
            Put("a", 2);
            Put("b", 3);
            Put("b", 4);
            var images = Record(data, log, () => db.Checkpoint());
            var final = data.ToArray();
            var wal = images.Last(x => Obsolete(x, null, final)).Wal;
            using var files = new Pair(null);
            for (var frame = 0; frame < (wal.Length - HeaderJournal.Size) / WalChecksum.FrameSize; frame++)
            {
                files.Install(final, Damage(wal, null, frame));
                using var again = files.Database("direct");
                again.GetCollection("a").FindById(1)["value"].AsInt32.Should().Be(2);
                again.GetCollection("b").FindById(1)["value"].AsInt32.Should().Be(4);
            }
        }

        [Fact]
        public void Recovery_of_a_damaged_obsolete_log_dies_at_each_write()
        {
            var image = CheckpointImages(null, 4, out var final).Last(x => Obsolete(x, null, x.Data));
            var frames = (image.Wal.Length - HeaderJournal.Size) / WalChecksum.FrameSize;
            using var files = new Pair(null);
            foreach (var frame in new[] { 0, 8, frames - 2, frames - 1 })
            {
                var wal = Damage(image.Wal, null, frame);
                files.Install(final, wal);
                files.Values("read-only").Should().Equal(Final);
                files.AssertUnchanged();
                foreach (var second in OpenImages((final, wal), null, 4))
                {
                    files.Install(second.Data, second.Wal);
                    files.Values("direct").Should().Equal(Final, "frame {0}", frame);
                }
            }
        }

        [Fact]
        public void Recovery_report_names_the_obsolete_frames()
        {
            var image = CheckpointImages(null, 4, out var final).Last(x => Obsolete(x, null, x.Data));
            using var files = new Pair(null);
            files.Install(final, image.Wal);
            using var db = files.Database("direct");
            var report = db.GetCollection("$database").FindAll().Single();
            report["recoveryDiscardedWalBytes"].AsInt64.Should().Be((image.Wal.Length - HeaderJournal.Size) / WalChecksum.FrameSize * WalChecksum.FrameSize);
            report["recoveryInvalidWalTail"].AsBoolean.Should().BeTrue();
        }

        [Fact]
        public void Damaged_data_page_beside_an_obsolete_log_is_named()
        {
            var image = CheckpointImages(null, 4, out var final).Last(x => Obsolete(x, null, x.Data));
            var page = BitConverter.ToUInt32(image.Wal, 0);
            final[page * PAGE_SIZE + 4000] ^= 1;
            using var files = new Pair(null);
            files.Install(final, image.Wal);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain($"page {page} is damaged, blank or missing in its data file").And.Contain("can be rebuilt");
        }

        [Fact]
        public void Commits_after_a_replayed_chain_of_the_previous_generation_survive()
        {
            var images = CheckpointImages(null, 2, out var final);
            var image = images.Last(x => Obsolete(x, null, final));
            using var files = new Pair(null);
            files.Install(image.Data, image.Wal);
            byte[] data, wal;
            using (var db = files.Database("direct"))
            {
                db.CheckpointSize = 0;
                Write(db, 6);
                (data, wal) = (Pair.Read(files.Filename), Pair.Read(files.LogName));
            }
            files.Install(data, wal);
            files.Values("direct").Should().Equal(Enumerable.Repeat(6, Documents));
        }

        [Fact]
        public void Log_with_pages_beyond_the_end_of_the_data_file_is_kept()
        {
            using var files = new Pair(null);
            var wal = Crash(null, 2).Wal;
            using var fresh = new Pair(null);
            using (fresh.Database("direct")) { }
            files.Install(Pair.Read(fresh.Filename), wal);
            files.RefusesTwice("direct");
        }

#if TESTING
        [Theory]
        [MemberData(nameof(Passwords))]
        public void Comparison_uses_the_data_stream_of_the_open(string password)
        {
            // An encrypted stream costs a key derivation and a sync, so a normal open must not add one.
            using var files = new Pair(password);
            var pair = Generations(password);
            int Opens(byte[] wal)
            {
                files.Install(pair.NewData, wal);
                var opens = 0;
                FileStreamFactory.AroundOpen = (name, access, share, stream) =>
                    { if (stream != null && name == files.Filename) opens++; };
                try
                {
                    using var engine = new LiteEngine(new EngineSettings { Filename = files.Filename, Password = password, ReadOnly = true });
                    return opens;
                }
                finally { FileStreamFactory.AroundOpen = null; }
            }
            var expected = Opens(new byte[0]);
            expected.Should().BeGreaterThan(0, "the hook sees the opens of this file");
            Opens(pair.NewWal).Should().Be(expected);
        }
#endif

        [Theory]
        [InlineData(4)]
        [InlineData(2)]
        public void Log_of_a_copy_that_went_another_way_is_kept(int syncs)
        {
            // Both logs have the salt of the common header. After 2 syncs, the new header still accepts it.
            (byte[] Data, byte[] Wal) GoOn(byte[] start, bool checkpoint, params int[] values)
            {
                using var data = new RecordingStream(start);
                using var log = new RecordingStream();
                using var engine = new LiteEngine(Settings(data, log, null, syncs));
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.CheckpointSize = 0;
                foreach (var value in values) Write(db, value);
                if (checkpoint) db.Checkpoint();
                return (data.ToArray(), log.ToArray());
            }
            var common = Crash(null, 1, checkpoint: true).Data;
            var data = GoOn(common, true, 2, 3, 4).Data;
            var wal = GoOn(common, false, 77).Wal;
            using var files = new Pair(null);
            foreach (var connection in new[] { "direct", "read-only", "shared", "shared-one-file" })
            {
                files.Install(data, wal);
                files.RefusesTwice(connection);
            }
            files.Install(common, wal);
            files.Values("direct").Should().Equal(Enumerable.Repeat(77, Documents));
        }
    }
}
