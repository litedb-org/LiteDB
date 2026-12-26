using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Exactly which damage excuses a difference, and what still counts as a log of a released engine.
    public partial class ForeignWal_Tests
    {
        /// <summary>Appends the intact record of a checkpoint that freed slots.</summary>
        private static void AddRetirementRecord(Frames log, byte[] salt)
        {
            var position = log.Log.Length / WalChecksum.FrameSize * PAGE_SIZE;
            var bytes = new byte[WalChecksum.FrameSize];
            var metadata = new BufferSlice(bytes, PAGE_SIZE, WalChecksum.MetadataSize);
            bytes[BasePage.P_PAGE_FORMAT] = PageChecksum.Checksummed;
            new BufferSlice(bytes, 0, PAGE_SIZE).Write(WalRetirement.Magic, WalRetirement.PageMarkerPosition);
            metadata.Write(WalChecksum.Magic, 0);
            Buffer.BlockCopy(salt, 0, bytes, PAGE_SIZE + 8, salt.Length);
            metadata.Write(position, 24);
            metadata.Write(WalRetirement.Magic, WalRetirement.RecordMarkerPosition);
            metadata.Write(WalRetirement.Crc(bytes), 4);
            WalChecksum.IsFrame(bytes, position).Should().BeTrue();
            log.Log.Position = log.Log.Length;
            log.Log.Write(bytes, 0, bytes.Length);
        }

        [Theory]
        [InlineData("nothing", false)]
        [InlineData("record", true)]
        [InlineData("footer", true)]
        public void Unconfirmed_version_before_the_newest_one_counts_only_beside_reclaimed_slots(string shownBy, bool reclaimed)
        {
            // Two pages have the version of transaction 2, whose confirmation can be the torn frame. One torn frame
            // alone would excuse one page.
            var log = new Frames().Add(SaltA, 2, 1, 2, confirmed: false).Add(SaltA, 2, 2, 2, confirmed: false)
                .Add(SaltA, 1, 1, 1, confirmed: false).Add(SaltA, 1, 2, 1);
            if (shownBy == "record") AddRetirementRecord(log, SaltA);
            log.Add(SaltA, 2, 3, 2).Tear(shownBy == "record" ? 5 : 4);
            var footer = log.Footer(SaltA);
            if (shownBy == "footer")
            {
                // The copy of the header names a record. The damage makes the footer unreadable, but it is still found.
                new BufferSlice(log.Log.GetBuffer(), (int)log.Log.Length - HeaderJournal.Size, PAGE_SIZE).Write((long)PAGE_SIZE, WalRetirement.RootPosition);
                footer = null;
                HeaderJournal.FindFooter(log.Log).Should().NotBeNull();
            }
            log.Beside(footer, 2, 2, 2).Should().Be(reclaimed ? Obsoleted : Missing);
        }

        [Fact]
        public void Version_of_an_older_confirmed_transaction_is_no_newer_one()
        {
            // Pages 1 and 2 have the version of transaction 1, so commit 2 is missing. The torn frame excuses one page.
            var log = new Frames().Add(SaltA, 1, 1, 1, confirmed: false).Add(SaltA, 1, 2, 1)
                .Add(SaltA, 2, 1, 2, confirmed: false).Add(SaltA, 2, 2, 2);
            AddRetirementRecord(log, SaltA);
            log.Add(SaltA, 3, 3, 3).Tear(5);
            log.Beside(log.Footer(SaltA), 1, 1, 3).Should().Be(Missing);
        }

        [Theory]
        [InlineData(0)]
        // From frame 128 on, positions counted in frames and in pages are a page apart.
        [InlineData(130)]
        public void Lost_confirmation_lies_behind_the_newest_intact_one(int before)
        {
            Frames Log()
            {
                var log = new Frames();
                for (var i = 0; i < before; i++) log.Add(SaltA, (uint)(100 + i), 4, 1);
                return log.Add(SaltA, 1, 1, 1, confirmed: false).Add(SaltA, 1, 2, 1, confirmed: false)
                    .Add(SaltA, 2, 1, 2, confirmed: false).Add(SaltA, 2, 2, 2, confirmed: false);
            }
            var behind = Log().Add(SaltA, 1, 4, 1).Add(SaltA, 2, 3, 2).Tear(before + 5);
            behind.Beside(behind.Footer(SaltA), 2, 2, 2, 1).Should().Be(Obsoleted);
            // The same frames; the torn one is older than the confirmation of transaction 1.
            var ahead = Log().Add(SaltA, 2, 3, 2).Add(SaltA, 1, 4, 1).Tear(before + 4);
            ahead.Beside(ahead.Footer(SaltA), 2, 2, 2, 1).Should().Be(Missing);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Damage_before_a_version_is_not_its_lost_confirmation(bool blankTail)
        {
            var log = new Frames().Add(SaltA, 1, 1, 1, confirmed: false).Add(SaltA, 1, 2, 1).Add(SaltA, 3, 3, 1).Tear(2)
                .Add(SaltA, 2, 1, 2, confirmed: false).Add(SaltA, 2, 2, 2, confirmed: false);
            if (blankTail)
            {
                // A blank slot was reclaimed; a confirmation is never in one.
                log.Add(SaltA, 4, 3, 1);
                Array.Clear(log.Log.GetBuffer(), 5 * WalChecksum.FrameSize, WalChecksum.FrameSize);
            }
            log.Beside(log.Footer(SaltA), 2, 2, 1).Should().Be(Missing);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Any_damaged_or_overwritten_frame_can_be_the_lost_confirmation(bool overwritten)
        {
            // Three pages differ and two frames were hit: the first one of them explains nothing.
            var log = new Frames().Add(SaltA, 9, 5, 1).Tear(0);
            for (var page = 1u; page <= 3; page++) log.Add(SaltA, 1, page, 1, confirmed: page == 3);
            for (var page = 1u; page <= 3; page++) log.Add(SaltA, 2, page, 2, confirmed: false);
            log.Add(overwritten ? OwnSalt : SaltA, 2, 4, 2);
            if (!overwritten) log.Tear(7);
            log.Beside(log.Footer(SaltA), 2, 2, 2, 2, 1).Should().Be(Obsoleted);
        }

        [Fact]
        public void Page_that_a_later_commit_replaced_does_not_hide_the_others_of_its_transaction()
        {
            var log = new Frames().Add(SaltA, 9, 3, 1).Tear(0).Add(SaltA, 1, 2, 1, confirmed: false).Add(SaltA, 1, 1, 1).Add(SaltA, 2, 1, 2);
            log.Beside(null, 2, 1).Should().Be(Obsoleted);
            log.Beside(null, 2, 0).Should().Be(Missing);
        }

        [Fact]
        public void Pages_of_a_released_log_have_to_be_consistent_only_behind_a_damaged_first_page()
        {
            byte[] Filled(int next) => LegacyPage(true, x =>
            {
                x.Write((ushort)100, BasePage.P_USED_BYTES);
                x.Write((ushort)20, BasePage.P_FRAGMENTED_BYTES);
                x.Write((ushort)next, BasePage.P_NEXT_FREE_POSITION);
            });
            const int end = PAGE_HEADER_SIZE + 120;
            var garbage = Enumerable.Repeat((byte)200, PAGE_SIZE).ToArray();
            Unreadable(garbage, Filled(end)).Should().BeTrue();
            Unreadable(garbage, Filled(end - 1)).Should().BeFalse();
            Unreadable(garbage, Filled(end + 1)).Should().BeFalse();
            Unreadable(garbage, Filled(end + 1), Filled(end)).Should().BeTrue("one page does not hide the commits after it");
            Unreadable(garbage, LegacyPage(false), Filled(end + 1)).Should().BeFalse("only the first page starts the log");
            Unreadable(Filled(end + 1)).Should().BeTrue("the log is this one page");
            Unreadable(new byte[BasePage.P_PAGE_FORMAT]).Should().BeFalse();
        }

        [Fact]
        public void First_page_that_begins_with_16_blank_bytes_is_not_of_a_released_engine()
        {
            // The salt of a trailer behind its lost magic. As the first page it has to prove no more than this.
            var salt = new byte[PAGE_SIZE];
            for (var i = 16; i < 24; i++) salt[i] = 7;
            Unreadable(salt).Should().BeFalse();
            // Page 0, and a transaction ID that leaves the second 8 bytes blank, still count.
            Unreadable(LegacyPage(true, x => { x.Write(0u, BasePage.P_PAGE_ID); x[BasePage.P_PAGE_TYPE] = (byte)PageType.Header; })).Should().BeTrue();
            Unreadable(LegacyPage(true, x => x.Write(0x10000u, BasePage.P_TRANSACTION_ID))).Should().BeTrue();
        }

        [Theory]
        [InlineData(0)]
        [InlineData(128)]
        public void Trailer_where_a_page_would_begin_is_never_content(int frame)
        {
            // Its other bytes can pass for the header of a 5.x page: no document can put them there.
            var log = new byte[(frame + 2) * WalChecksum.FrameSize];
            Buffer.BlockCopy(LegacyPage(true), 0, log, 0, PAGE_SIZE);
            var start = frame * WalChecksum.FrameSize + PAGE_SIZE;
            (start % PAGE_SIZE).Should().Be(0);
            var trailer = new BufferSlice(log, start, WalChecksum.MetadataSize);
            trailer.Write(WalChecksum.Magic, 0);
            trailer[BasePage.P_PAGE_TYPE] = (byte)PageType.Data;
            trailer.Write(7u, BasePage.P_TRANSACTION_ID);
            trailer.Write((long)frame * PAGE_SIZE, 24);
            WalChecksum.IsTrailer(trailer, (long)frame * PAGE_SIZE).Should().BeTrue();
            DiskService.IsWalPagePrefix(trailer).Should().BeTrue();
            Unreadable(log).Should().BeFalse();
        }

        [Fact]
        public void Lookalike_in_a_released_log_with_a_damaged_first_page_is_still_content()
        {
            var log = ReleasedLog(true);
            for (var i = 0; i < PAGE_SIZE; i++) log[i] = 200;
            // The page that holds the bytes begins with the header of a 5.x page, the one before it need not.
            for (var i = 4 * PAGE_SIZE; i < 5 * PAGE_SIZE; i++) log[i] = 200;
            new BufferSlice(log, 5 * PAGE_SIZE, PAGE_SIZE).Write((ushort)0, BasePage.P_USED_BYTES);
            new BufferSlice(log, 5 * PAGE_SIZE, PAGE_SIZE).Write((ushort)0, BasePage.P_FRAGMENTED_BYTES);
            new BufferSlice(log, 5 * PAGE_SIZE, PAGE_SIZE).Write((ushort)PAGE_HEADER_SIZE, BasePage.P_NEXT_FREE_POSITION);
            Unreadable(log).Should().BeTrue();
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void Lookalike_in_any_page_does_not_stop_the_own_data_file(int frame)
        {
            var log = ReleasedLog(false);
            var frames = new Frames();
            for (var i = 0u; i <= frame; i++) frames.Add(OwnSalt, i + 1, 1, 1);
            var trailer = frame * WalChecksum.FrameSize + PAGE_SIZE;
            Buffer.BlockCopy(frames.Log.ToArray(), trailer, log, trailer, WalChecksum.TrailerIdentityBytes);
            using var files = new Pair(null);
            files.Install(ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db"), log);
            files.Open("read-only").Should().BeNull();
            files.AssertUnchanged();
        }

        [Fact]
        public void Intact_frame_is_recognized_also_when_its_content_looks_like_a_released_page()
        {
            // The document of frame 4 has a 5.x page header where a page of a 5.x log would begin.
            const int frame = 4;
            var log = new Frames();
            for (var i = 0u; i < frame; i++) log.Add(OwnSalt, i + 1, 1, 1);
            var bytes = new byte[(frame + 1) * WalChecksum.FrameSize];
            var page = new BufferSlice(bytes, frame * WalChecksum.FrameSize, PAGE_SIZE);
            Buffer.BlockCopy(Page(1, 1), 0, bytes, page.Offset, PAGE_SIZE);
            Buffer.BlockCopy(LegacyPage(true), 0, bytes, (frame + 1) * PAGE_SIZE, PAGE_HEADER_SIZE);
            page.Write(9u, BasePage.P_TRANSACTION_ID);
            page.Write(true, BasePage.P_IS_CONFIRMED);
            var checksums = new WalChecksum();
            checksums.Reset(OwnSalt);
            checksums.Prepare(page, new BufferSlice(bytes, page.Offset + PAGE_SIZE, WalChecksum.MetadataSize), frame * PAGE_SIZE);
            WalChecksum.IsFrame(bytes.Skip(page.Offset).ToArray(), frame * PAGE_SIZE).Should().BeTrue();
            ForeignWal.IsInReleasedPage(new MemoryStream(bytes), frame).Should().BeTrue();
            using var files = new Pair(null);
            files.Install(ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db"), bytes);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain("WAL frames of a converted database");
        }

        [Theory]
        [InlineData(1u)]
        [InlineData(257u)]
        public void One_plain_page_that_starts_like_an_encrypted_log_is_named(uint page)
        {
            using var files = new Pair("wal-secret");
            files.Install(Crash("wal-secret", 2, true).Data, new Frames().Add(SaltA, 1, page, 1).Log.ToArray().Take(PAGE_SIZE).ToArray());
            files.Open("direct").Should().BeAssignableTo<LiteException>().Which.ErrorCode.Should().Be(LiteException.NOT_ENCRYPTED);
            files.AssertUnchanged();
        }

        [Fact]
        public void Refusal_of_a_reader_says_that_a_writer_would_delete_the_log()
        {
            using var files = new Pair(null);
            files.Install(Crash(null, 2, checkpoint: true).Data, Crash(null, 1).Wal);
            files.Open("read-only").Message.Should().Contain("Opening it for writing would delete the log file 'test-log.db'").And.Contain("do not delete it");
            files.Open("direct").Message.Should().Contain("Opening it would delete the log file 'test-log.db'");
        }

        [Fact]
        public void Plain_log_stream_beside_an_encrypted_one_is_named()
        {
            var (data, wal) = (Crash("wal-secret", 2, true).Data, Crash(null, 1).Wal);
            using var dataStream = new RecordingStream(data);
            using var logStream = new RecordingStream(wal);
            var error = Xunit.Record.Exception(() => new LiteEngine(Settings(dataStream, logStream, "wal-secret", 4)).Dispose())
                .Should().BeAssignableTo<LiteException>().Subject;
            error.ErrorCode.Should().Be(LiteException.NOT_ENCRYPTED);
            error.Message.Should().Contain("its log is not encrypted, or its first page is damaged").And.Contain("This is about the content of the log stream.")
                .And.Contain("open the data with an empty log stream").And.NotContain("log file");
            logStream.ToArray().Should().Equal(wal);
        }

        [Fact]
        public void Log_that_went_away_is_looked_at_again_when_it_comes_back()
        {
            using var files = new Pair("wal-secret");
            var plain = Crash(null, 1).Wal.Take(WalChecksum.FrameSize).ToArray();
            files.Install(null, plain);
            var factory = new FileStreamFactory(files.LogName, "wal-secret", false, false, isLog: true);
            factory.BeforeReadFirstPage = () => File.Delete(files.LogName);
            factory.GetLength().Should().Be(0);
            factory.BeforeReadFirstPage = null;
            files.Install(null, plain);
            factory.GetLength().Should().Be(plain.Length);
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void Log_that_could_not_be_read_is_looked_at_again()
        {
            if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
            using var files = new Pair("wal-secret");
            files.Install(null, Crash(null, 1).Wal.Take(PAGE_SIZE).ToArray());
            var factory = new FileStreamFactory(files.LogName, "wal-secret", true, false, isLog: true);
            File.SetUnixFileMode(files.LogName, UnixFileMode.None);
            factory.GetLength().Should().Be(0);
            File.SetUnixFileMode(files.LogName, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            factory.GetLength().Should().Be(PAGE_SIZE);
        }

        [Fact]
        public void Short_log_that_this_account_may_not_read_is_kept_by_one_file_Shared()
        {
            if (OperatingSystem.IsWindows() || Environment.UserName == "root" || !Connections.Contains("shared-one-file")) return;
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var files = new Pair("wal-secret");
            foreach (var password in new[] { null, "wal-secret" })
            foreach (var length in new[] { PAGE_SIZE, WalChecksum.FrameSize, 2 * PAGE_SIZE })
            {
                files.Install(Crash("wal-secret", 2, true).Data, Crash(password, 1).Wal.Take(length).ToArray());
                File.SetUnixFileMode(files.LogName, UnixFileMode.None);
                files.Open("shared-one-file").Should().BeOfType<UnauthorizedAccessException>();
                FluentActions.Invoking(() => { using var db = files.Database("shared-one-file"); Write(db, 3); }).Should().Throw<UnauthorizedAccessException>();
                LiteDatabase.ReleaseAllIdle();
                File.SetUnixFileMode(files.LogName, mode);
                files.AssertUnchanged();
            }
        }
#endif
    }
}
