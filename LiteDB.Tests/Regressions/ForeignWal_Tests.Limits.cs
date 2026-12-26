using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // What damage may excuse, and what it may not.
    public partial class ForeignWal_Tests
    {
        private sealed class CountingStream : MemoryStream
        {
            internal long BytesRead;
            internal CountingStream(byte[] bytes) : base(bytes) { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                var read = base.Read(buffer, offset, count);
                BytesRead += read;
                return read;
            }
        }

        [Fact]
        public void Own_log_costs_one_frame()
        {
            var log = new Frames();
            for (var i = 1u; i <= 20; i++) log.Add(OwnSalt, i, 1, (byte)i);
            using var counted = new CountingStream(log.Log.ToArray());
            using var data = new CountingStream(Header(OwnSalt, 0));
            ForeignWal.Inspect(counted, data, new BufferSlice(Header(OwnSalt, 0), 0, PAGE_SIZE), null, out _).Should().Be(ForeignWal.Content.Ordinary);
            counted.BytesRead.Should().Be(WalChecksum.FrameSize);
            data.BytesRead.Should().Be(0);
        }

        [Fact]
        public void Older_version_that_an_intact_commit_replaced_excuses_nothing()
        {
            // The first commit wrote what the older copy has. Three pages differ, one frame is torn.
            var log = new Frames();
            for (var value = 1; value <= 2; value++)
            for (var page = 1u; page <= 3; page++) log.Add(SaltA, (uint)value * 10 + page, page, (byte)value);
            log.Add(SaltA, 40, 4, 4).Tear(6);
            var footer = log.Footer(SaltA);
            log.Beside(footer, 1, 1, 1, 0).Should().Be(Missing);
            log.Beside(footer, 1, 2, 2, 0).Should().Be(Obsoleted, "the torn frame can hold a newer version of page 1");
        }

        [Fact]
        public void Newest_version_in_a_transaction_with_a_torn_confirmation_is_known()
        {
            var log = new Frames().Add(SaltA, 1, 1, 1, confirmed: false).Add(SaltA, 1, 2, 1, confirmed: false).Add(SaltA, 1, 3, 1)
                .Add(SaltA, 2, 1, 2, confirmed: false).Add(SaltA, 2, 2, 2, confirmed: false).Add(SaltA, 2, 3, 2).Tear(5);
            var footer = log.Footer(SaltA);
            log.Beside(footer, 2, 2, 2).Should().Be(Obsoleted);
            log.Beside(footer, 0, 0, 0).Should().Be(Missing);
        }

        [Fact]
        public void Damaged_frames_excuse_pages_once_and_not_per_generation()
        {
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltB, 1, 2, 1).Add(SaltB, 2, 3, 1).Add(OwnSalt, 1, 9, 9);
            log.Beside(null, 0, 1, 1).Should().Be(Obsoleted, "one frame was overwritten");
            log.Beside(null, 1, 0, 1).Should().Be(Obsoleted);
            // Counted with the frames of all generations that are not its own, two pages differ.
            log.Beside(null, 0, 0, 1).Should().Be(Missing);
        }

        [Theory]
        [InlineData(null, 4)]
        [InlineData("wal-secret", 4)]
        [InlineData(null, 2)]
        public void Half_damaged_footer_after_whole_frames_excuses_nothing(string password, int syncs)
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, password, syncs));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            var old = data.ToArray();
            Write(db, 0);
            db.Checkpoint();
            db.GetCollection("docs").Update(new BsonDocument { ["_id"] = 1, ["value"] = 1, ["payload"] = new string('x', 700) });
            var images = Record(data, log, () => db.Checkpoint());
            var footer = images.Last(x => x.Wal.Length > Preamble(password)).Wal;
            using var files = new Pair(password);
            foreach (var half in new[] { PAGE_SIZE, HeaderJournal.Size })
            {
                files.Install(old, ConvertedWalFiles.Rewrite(footer, password, bytes => bytes[bytes.Length - half + 200] ^= 1));
                files.RefusesTwice("direct");
                // Beside its own data file nothing is missing.
                files.Install(data.ToArray(), ConvertedWalFiles.Rewrite(footer, password, bytes => bytes[bytes.Length - half + 200] ^= 1));
                files.Open("direct").Should().BeNull();
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Longer_next_commit_that_was_lost_leaves_the_footer_in_the_middle(string password)
        {
            // The truncation was lost, the new length was kept, and one sector of the new commit arrived.
            var image = CheckpointImages(password, 4, out var final).Last(x => Obsolete(x, password, x.Data));
            var grown = image.Wal.Concat(new byte[5 * PAGE_SIZE]).ToArray();
            using var files = new Pair(password);
            for (var frame = 0; frame < (image.Wal.Length - Preamble(password) - HeaderJournal.Size) / WalChecksum.FrameSize; frame++)
            {
                files.Install(final, Damage(grown, password, frame));
                files.Values("direct").Should().Equal(Final, "frame {0} was copied before", frame);
            }
        }

        [Fact]
        public void Damaged_page_of_a_released_log_does_not_hide_the_commits_after_it()
        {
            var damaged = LegacyPage(false, x => x[BasePage.P_PAGE_TYPE] = 99);
            Unreadable(damaged, LegacyPage(true)).Should().BeTrue();
            using var files = new Pair(null);
            foreach (var data in new[] { null, Crash(null, 2, true).Data })
            {
                files.Install(data, damaged.Concat(LegacyPage(true)).ToArray());
                files.RefusesTwice("direct");
            }
        }

        [Fact]
        public void Trailer_in_any_frame_shows_that_no_released_engine_wrote_the_log()
        {
            var second = new Frames().Add(OwnSalt, 1, 1, 1).Add(OwnSalt, 2, 1, 1).Tear(0).Tear(1).Log.ToArray();
            // The first page is garbage, and bytes behind it can pass for a commit of 5.x.
            for (var i = 0; i < PAGE_SIZE; i++) second[i] = 200;
            Buffer.BlockCopy(LegacyPage(true), 0, second, PAGE_SIZE, WalChecksum.MetadataSize);
            var control = second.ToArray();
            Array.Clear(control, WalChecksum.FrameSize + PAGE_SIZE, WalChecksum.MetadataSize);
            Unreadable(control).Should().BeTrue();
            Unreadable(second).Should().BeFalse();
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void Released_data_file_beside_a_converted_log_with_blank_first_frames_is_refused(int blank)
        {
            var wal = Crash(null, 1).Wal;
            Array.Clear(wal, 0, blank * WalChecksum.FrameSize);
            using var files = new Pair(null);
            files.Install(ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db"), wal);
            files.RefusesTwice("direct");
        }

        [Fact]
        public void Blank_page_as_encrypted_log_is_no_plain_log()
        {
            // An interrupted write of the preamble on storage without a device sync.
            using var files = new Pair("wal-secret");
            files.Install(Crash("wal-secret", 2, true).Data, new byte[PAGE_SIZE]);
            files.Values("read-only").Should().Equal(Enumerable.Repeat(2, Documents));
            files.AssertUnchanged();
            using var log = new MemoryStream(new byte[PAGE_SIZE]);
            new StreamFactory(log, "wal-secret", isLog: true).GetLength().Should().Be(0);
        }

        [Fact]
        public void Data_file_that_was_cut_off_is_not_only_called_foreign()
        {
            var image = CheckpointImages(null, 4, out var final).Last(x => Obsolete(x, null, x.Data));
            using var files = new Pair(null);
            files.Install(final.Take(4 * PAGE_SIZE).ToArray(), image.Wal);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain("missing in its data file").And.Contain("damaged or cut off");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Refusal_for_streams_and_read_only_opens_says_what_is_true_there(bool orphan)
        {
            using var data = new RecordingStream(orphan ? new byte[0] : Crash(null, 2, true).Data);
            using var log = new RecordingStream(Crash(null, 1).Wal);
            Xunit.Record.Exception(() => new LiteEngine(Settings(data, log, null, 4)).Dispose()).Should().BeOfType<LiteException>()
                .Which.Message.Should().Contain("the content of the log stream").And.Contain("an empty log stream").And.NotContain("file ':");
            if (orphan) return;
            using var files = new Pair(null);
            files.Install(data.ToArray(), log.ToArray());
            files.Open("read-only").Message.Should().Contain("Opening it for writing would delete the log file 'test-log.db'");
        }
    }
}
