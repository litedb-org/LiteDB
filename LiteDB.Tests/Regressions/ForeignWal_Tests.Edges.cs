using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // The limits of what damage excuses, and the words of the refusals.
    public partial class ForeignWal_Tests
    {
        [Fact]
        public void Torn_own_frame_at_the_start_does_not_hide_the_commits_after_it()
        {
            // Its salt is readable, but only an intact frame shows that the log continues this data file.
            var log = new Frames().Add(OwnSalt, 1, 9, 9).Add(SaltA, 1, 1, 1).Add(SaltA, 2, 2, 1).Tear(0);
            log.Beside(null, 0, 0).Should().Be(Missing);
            log.Beside(null, 1, 0).Should().Be(Obsoleted, "the torn frame can have held the newest version of page 2");
        }

        [Fact]
        public void Own_frame_before_all_others_shows_that_they_were_checkpointed()
        {
            var log = new Frames().Add(OwnSalt, 1, 9, 9).Add(OwnSalt, 2, 9, 9).Add(SaltA, 1, 1, 1).Add(SaltA, 2, 2, 1).Add(SaltA, 3, 3, 1).Tear(0);
            log.Beside(null, 0, 0, 0).Should().Be(ForeignWal.Content.Ordinary);
        }

        [Fact]
        public void Blank_frame_is_no_damage()
        {
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 2, 1, 2, confirmed: false).Add(SaltA, 2, 2, 2).Add(SaltA, 3, 3, 1);
            Array.Clear(log.Log.GetBuffer(), 2 * WalChecksum.FrameSize, WalChecksum.FrameSize);
            // A transaction without a confirmation counts only where one was torn or overwritten.
            log.Beside(log.Footer(SaltA), 2, 2, 1).Should().Be(Missing);
        }

        [Theory]
        [InlineData("")]
        [InlineData("record")]
        [InlineData("footer")]
        public void Frame_that_a_failed_sync_left_blank_can_hide_a_copied_page(string more)
        {
            // The header copied the chain through sequence 100, but the log ends before. The file system kept the length only.
            var previous = WalGeneration.Predecessor(OwnSalt);
            var log = new Frames().Add(previous, 1, 1, 5).Add(previous, 2, 2, 5);
            Array.Clear(log.Log.GetBuffer(), WalChecksum.FrameSize, WalChecksum.FrameSize);
            if (more == "record") AddRetirementRecord(log, previous);
            // A blank frame beside a record is a reclaimed slot, and before a footer it was blank when that was written.
            log.Beside(more == "footer" ? log.Footer(previous) : null, 100, out _, 0, 0).Should().Be(more == "" ? Obsoleted : Missing);
        }

        [Theory]
        [InlineData(500)]
        [InlineData(WalRetirement.PageMarkerPosition)]
        [InlineData(PAGE_SIZE)]
        [InlineData(PAGE_SIZE + 8)]
        [InlineData(PAGE_SIZE + WalRetirement.RecordMarkerPosition)]
        public void Damaged_record_still_shows_that_blank_slots_were_reclaimed(int damaged)
        {
            var previous = WalGeneration.Predecessor(OwnSalt);
            var log = new Frames();
            for (var page = 1u; page <= 5; page++) log.Add(previous, page, page, 5);
            Array.Clear(log.Log.GetBuffer(), WalChecksum.FrameSize, 2 * WalChecksum.FrameSize);
            AddRetirementRecord(log, previous);
            log.Log.GetBuffer()[5 * WalChecksum.FrameSize + damaged] ^= 1;
            // One frame is damaged, so one page can differ.
            log.Beside(null, 100, out _, 5, 0, 0, 5, 0).Should().Be(Obsoleted);
            log.Beside(null, 100, out _, 5, 0, 0, 0, 0).Should().Be(Missing);
        }

        [Theory]
        [InlineData(48)]
        [InlineData(PAGE_SIZE)]
        [InlineData(WalChecksum.FrameSize - 1)]
        public void Record_that_was_cut_off_still_shows_that_blank_slots_were_reclaimed(int length)
        {
            var previous = WalGeneration.Predecessor(OwnSalt);
            var log = new Frames();
            for (var page = 1u; page <= 5; page++) log.Add(previous, page, page, 5);
            Array.Clear(log.Log.GetBuffer(), WalChecksum.FrameSize, 2 * WalChecksum.FrameSize);
            log.Beside(null, 100, out _, 5, 0, 0, 0, 0).Should().Be(Obsoleted, "the blank frames can be lost writes");
            AddRetirementRecord(log, previous);
            log.Log.SetLength(5 * WalChecksum.FrameSize + length);
            log.Beside(null, 100, out _, 5, 0, 0, 0, 0).Should().Be(Missing);
        }

        [Fact]
        public void Only_an_intact_record_lets_an_earlier_frame_be_the_newer_version()
        {
            var previous = WalGeneration.Predecessor(OwnSalt);
            foreach (var intact in new[] { true, false })
            {
                // Transaction 2 used a reclaimed slot. One frame is torn: its confirmation, or the record.
                var log = new Frames().Add(previous, 2, 1, 2, confirmed: false).Add(previous, 1, 2, 1, confirmed: false).Add(previous, 1, 1, 1);
                AddRetirementRecord(log, previous);
                if (intact) log.Add(previous, 2, 3, 2).Tear(4);
                else log.Tear(3);
                log.Beside(null, 100, out _, 2, 1).Should().Be(Obsoleted);
                log.Beside(null, 100, out _, 2, 7).Should().Be(intact ? Obsoleted : Missing, "the torn frame excuses one page");
            }
        }

        [Fact]
        public void Blank_frame_of_a_copied_chain_counts_beside_frames_of_another_one()
        {
            var log = new Frames().Add(WalGeneration.Predecessor(OwnSalt), 1, 1, 1).Add(SaltA, 1, 2, 1).Add(SaltA, 2, 3, 1, confirmed: false);
            Array.Clear(log.Log.GetBuffer(), WalChecksum.FrameSize, WalChecksum.FrameSize);
            log.Beside(null, 100, out _, 2).Should().Be(Obsoleted);
        }

        [Fact]
        public void Damaged_salt_that_looks_like_the_own_one_makes_blank_slots_no_damage()
        {
            // The header names a sequence, but this log is not the chain that it copied.
            var log = new Frames();
            for (var page = 1u; page <= 4; page++) log.Add(SaltA, page, page, 5);
            Array.Clear(log.Log.GetBuffer(), WalChecksum.FrameSize, 2 * WalChecksum.FrameSize);
            log.Add(OwnSalt, 5, 5, 5).Tear(4);
            log.Beside(null, 100, out _, 0, 0, 0, 0).Should().Be(Missing);
        }

        [Fact]
        public void Blank_frame_hides_nothing_in_a_log_that_the_header_did_not_copy()
        {
            var log = new Frames().Add(SaltA, 1, 1, 5, confirmed: false).Add(SaltA, 1, 2, 5).Add(SaltA, 2, 3, 5).Add(OwnSalt, 1, 4, 1);
            Array.Clear(log.Log.GetBuffer(), 2 * WalChecksum.FrameSize, WalChecksum.FrameSize);
            log.Beside(null, 0, 0, 0, 1).Should().Be(Missing);
        }

        [Fact]
        public void Blank_frame_can_be_the_lost_confirmation_of_newer_versions()
        {
            var previous = WalGeneration.Predecessor(OwnSalt);
            var log = new Frames();
            for (var page = 1u; page <= 3; page++) log.Add(previous, 1, page, 1, confirmed: page == 3);
            for (var page = 1u; page <= 3; page++) log.Add(previous, 2, page, 2, confirmed: false);
            log.Add(previous, 2, 4, 2);
            Array.Clear(log.Log.GetBuffer(), 6 * WalChecksum.FrameSize, WalChecksum.FrameSize);
            log.Beside(null, 100, out _, 2, 2, 2, 2).Should().Be(Obsoleted);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Damage_hides_no_commit_after_the_sequence_that_the_header_copied(bool blank)
        {
            var previous = WalGeneration.Predecessor(OwnSalt);
            var log = new Frames().Add(previous, 1, 1, 1).Add(previous, 2, 2, 1).Add(previous, 3, 3, 7);
            if (blank) Array.Clear(log.Log.GetBuffer(), WalChecksum.FrameSize, WalChecksum.FrameSize);
            else log.Tear(1);
            log.Beside(null, 3, out _, 1, 1, 0).Should().Be(Obsoleted, "it can have held a newer version of page 3");
            log.Beside(null, 2, out var missing, 1, 1, 0).Should().Be(Missing, "commit 3 came after the checkpoint");
            missing.Should().Be(3);
        }

        [Fact]
        public void Known_newest_version_uses_nothing_of_what_the_torn_frames_allow()
        {
            // Page 1 is compared first. Its newest version is intact; that of page 2 was torn with the confirmation.
            var log = new Frames().Add(SaltA, 1, 2, 1, confirmed: false).Add(SaltA, 1, 1, 1)
                .Add(SaltA, 2, 1, 2, confirmed: false).Add(SaltA, 2, 2, 2).Tear(3);
            log.Beside(log.Footer(SaltA), 2, 2).Should().Be(Obsoleted);
        }

        [Fact]
        public void Every_version_without_a_confirmation_can_be_the_newest()
        {
            // Transaction 2 wrote page 1 twice and lost its confirmation; transaction 3 was rolled back.
            var log = new Frames().Add(SaltA, 1, 2, 1, confirmed: false).Add(SaltA, 1, 1, 1)
                .Add(SaltA, 2, 1, 2, confirmed: false).Add(SaltA, 2, 1, 3, confirmed: false).Add(SaltA, 2, 2, 2).Tear(4)
                .Add(SaltA, 3, 1, 9, confirmed: false);
            log.Beside(log.Footer(SaltA), 3, 2).Should().Be(Obsoleted);
        }

        [Fact]
        public void Older_version_in_a_confirmed_transaction_of_many_pages_excuses_nothing()
        {
            // Only the last page of a transaction has the mark, so the mark of the transaction decides, not of the page.
            var log = new Frames().Add(SaltA, 1, 1, 1, confirmed: false).Add(SaltA, 1, 2, 1)
                .Add(SaltA, 2, 1, 2, confirmed: false).Add(SaltA, 2, 2, 2).Add(SaltA, 3, 3, 3).Tear(4);
            var footer = log.Footer(SaltA);
            log.Beside(footer, 1, 1, 3).Should().Be(Missing, "two pages are older and one frame is torn");
            log.Beside(footer, 2, 1, 3).Should().Be(Obsoleted);
        }

        [Fact]
        public void Blank_page_and_a_page_beyond_the_end_are_damaged()
        {
            var data = new MemoryStream(Header(OwnSalt, 0).Concat(Page(1, 1)).Concat(new byte[PAGE_SIZE + 100]).ToArray());
            Enumerable.Range(1, 3).Select(x => ForeignWal.IsDamaged(data, (uint)x)).Should().Equal(false, true, true);
        }

        [Fact]
        public void Last_footer_is_found_also_without_frames()
        {
            var frames = new Frames();
            frames.Footer(SaltA);
            HeaderJournal.FindFooter(frames.Log).Should().Be(0);
            frames.Footer(SaltA);
            HeaderJournal.FindFooter(frames.Log).Should().Be(frames.Log.Length - HeaderJournal.Size, "the last one counts");
        }

        [Fact]
        public void Trailer_counts_from_its_position_on_and_only_there()
        {
            byte[] Trailer(int frame) => new Frames().Add(OwnSalt, 1, 1, 1).Add(OwnSalt, 2, 1, 1).Log.ToArray()
                .Skip(frame * WalChecksum.FrameSize + PAGE_SIZE).Take(WalChecksum.MetadataSize).ToArray();
            Unreadable(LegacyPage(true), Trailer(0).Take(WalChecksum.TrailerIdentityBytes).ToArray()).Should().BeFalse();
            Unreadable(LegacyPage(true), Trailer(0).Take(WalChecksum.TrailerIdentityBytes - 1).ToArray()).Should().BeTrue("the position is cut off");
            Unreadable(LegacyPage(true), Trailer(1)).Should().BeTrue("it is not the trailer of the first frame");
        }

        [Fact]
        public void Released_data_file_beside_a_converted_log_with_only_its_last_frame_is_refused()
        {
            var all = Crash(null, 1).Wal;
            using var files = new Pair(null);
            foreach (var frames in new[] { 2, all.Length / WalChecksum.FrameSize })
            {
                // Without the padding, so that the frame ends with the file.
                var wal = all.Take(frames * WalChecksum.FrameSize).ToArray();
                Array.Clear(wal, 0, wal.Length - WalChecksum.FrameSize);
                files.Install(ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db"), wal);
                files.RefusesTwice("direct");
                files.Open("direct").Message.Should().Contain("WAL frames of a converted database");
            }
        }

        [Fact]
        public void Refusals_say_what_is_true_for_this_log()
        {
            using var files = new Pair(null);
            files.Install(null, Crash(null, 1).Wal);
            files.Open("direct").Message.Should().Contain("its log holds committed transactions").And.Contain("Opening it would delete")
                .And.NotContain("encrypted").And.NotContain("stream");
            files.Install(null, Crash("wal-secret", 1).Wal);
            files.Open("direct").Message.Should().Contain("its log is encrypted and can hold committed transactions");
            // A healthy page that differs is not called damaged.
            files.Install(Crash(null, 2, checkpoint: true).Data, Crash(null, 1).Wal);
            files.Open("direct").Message.Should().Contain("differs").And.NotContain("damaged").And.Contain("Opening it would delete");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void One_page_of_an_encrypted_log_is_blank_only_as_a_whole(bool stream)
        {
            var bytes = new byte[PAGE_SIZE];
            bytes[PAGE_SIZE - 1] = 1;
            using var file = new Pair("wal-secret");
            file.Install(null, bytes);
            using var log = new MemoryStream(bytes);
            IStreamFactory factory = stream
                ? (IStreamFactory)new StreamFactory(log, "wal-secret", isLog: true)
                : new FileStreamFactory(file.LogName, "wal-secret", false, false, isLog: true);
            // Asked more than once by one open.
            for (var i = 0; i < 2; i++) factory.GetLength().Should().Be(PAGE_SIZE);
        }
    }
}
