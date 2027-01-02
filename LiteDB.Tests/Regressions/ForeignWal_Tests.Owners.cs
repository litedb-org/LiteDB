using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Whose log it is: damage that does not matter, other passwords, and the conversion of another file.
    public partial class ForeignWal_Tests
    {
        [Theory]
        [InlineData(20)]
        [InlineData(100)]
        [InlineData(4096)]
        [InlineData(PAGE_SIZE - 1)]
        public void Damage_to_unused_bytes_of_the_preamble_costs_no_commit(int position)
        {
            var (data, wal) = Crash("wal-secret", 1);
            wal[position] ^= 1;
            using var files = new Pair("wal-secret");
            foreach (var connection in Connections)
            {
                files.Install(data, wal);
                files.Values(connection).Should().Equal(Enumerable.Repeat(1, Documents));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Log_with_another_password_is_named(bool orphan)
        {
            using var files = new Pair("wal-secret");
            files.Install(orphan ? null : Crash("wal-secret", 2, true).Data, Crash("other-secret", 1).Wal);
            var error = files.Open("direct").Should().BeAssignableTo<LiteException>().Subject;
            error.ErrorCode.Should().Be(LiteException.INVALID_PASSWORD);
            error.Message.Should().Contain("encrypted with another one").And.Contain("'test-log.db'").And.NotContain("would delete");
            files.AssertUnchanged();
        }

        [Fact]
        public void Log_with_a_blank_password_check_is_named()
        {
            var (data, wal) = Crash("wal-secret", 1);
            Array.Clear(wal, 32, 32);
            using var files = new Pair("wal-secret");
            files.Install(data, wal);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain("first page is damaged").And.Contain("'test-log.db'").And.NotContain("would delete");
        }

        [Fact]
        public void Conversion_records_of_another_released_file_do_not_replace_its_header()
        {
            using var data = new RecordingStream(ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db"));
            using var log = new RecordingStream();
            var records = Record(data, log, () => new LiteEngine(Settings(data, log, null, 4)).Dispose())
                .Where(x => x.Wal.Length >= 3 * PAGE_SIZE).Select(x => x.Wal).ToArray();
            records.Select(x => x.Length).Distinct().Count().Should().BeGreaterThan(1, "a prepared and a confirmed backup");
            var other = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-plain.db");
            using var files = new Pair(null);
            foreach (var wal in records)
            foreach (var connection in Connections)
            {
                files.Install(other, wal);
                files.RefusesTwice(connection);
            }
            // The same database, with more pages.
            var grown = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db");
            var header = new BufferSlice(grown, 0, PAGE_SIZE);
            header.Write(header.ReadUInt32(HeaderPage.P_LAST_PAGE_ID) + 1, HeaderPage.P_LAST_PAGE_ID);
            // The last images are the modern log of the index migration, after the conversion.
            files.Install(grown.Concat(new byte[PAGE_SIZE]).ToArray(), records.Last(x => HeaderJournal.Read(new MemoryStream(x))?.Legacy == true));
            files.RefusesTwice("direct");
        }

        [Fact]
        public void Intact_footer_of_the_own_generation_shows_that_the_frames_before_it_are_obsolete()
        {
            // A 2-sync checkpoint lost its only sync: the footer arrived, the truncation before it and a frame did not.
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 2, 2, 1).Add(SaltA, 3, 3, 1).Tear(2);
            var footer = log.Footer(OwnSalt);
            log.Beside(footer, 1, 0, 0).Should().Be(Obsoleted, "the torn frame can have held page 2");
            log.Beside(footer, 0, 0, 0).Should().Be(Missing);
            // The footer of a third generation proves nothing.
            log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 2, 2, 1).Add(SaltA, 3, 3, 1).Tear(2);
            log.Beside(log.Footer(SaltB), 1, 0, 0).Should().Be(Missing);
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void Log_file_whose_name_starts_with_a_colon_is_no_stream()
        {
            if (OperatingSystem.IsWindows()) return;
            using var files = new Pair(null);
            files.Install(null, Crash(null, 1).Wal);
            var directory = Path.GetDirectoryName(files.Filename);
            File.Move(files.LogName, Path.Combine(directory, ":a-log.db"));
            Xunit.Record.Exception(() => new LiteDatabase(Path.Combine(directory, ":a.db")).Dispose())
                .Should().BeOfType<LiteException>().Which.Message.Should().Contain("the log file ':a-log.db'").And.Contain("Keep both files");
        }
#endif
    }
}
