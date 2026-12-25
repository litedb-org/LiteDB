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
    // The data file is missing, empty or cut off, or the log has another format or encryption.
    public partial class ForeignWal_Tests
    {
        public static IEnumerable<object[]> Cuts()
        {
            foreach (var length in new[] { 0, 1, 64, 5000, PAGE_SIZE })
            foreach (var connection in new[] { "direct", "shared", "shared-one-file", "read-only" })
                yield return new object[] { length, connection };
        }

        [Theory]
        [MemberData(nameof(Cuts))]
        public void Encrypted_data_file_that_ends_in_its_first_page_does_not_cost_the_log(int length, string connection)
        {
            var (data, wal) = Crash("wal-secret", 1);
            using var files = new Pair("wal-secret");
            files.Install(data.Take(length).ToArray(), wal);
            files.RefusesTwice(connection);
            files.Install(data, wal);
            files.Values(connection).Should().Equal(Enumerable.Repeat(1, Documents));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Interrupted_creation_opens(string password)
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            var images = Record(data, log, () => new LiteEngine(Settings(data, log, password, 4)).Dispose());
            images.Should().Contain(x => x.Data.Length <= PAGE_SIZE);
            var wal = Crash(password, 1).Wal;
            // Logs without a commit: none, the preamble alone, and frames before the first confirmation.
            var logs = new[] { new byte[0], wal.Take(Preamble(password)).ToArray(), wal.Take(wal.Length - WalChecksum.FrameSize).ToArray() };
            foreach (var image in images)
            foreach (var empty in logs)
            {
                using var files = new Pair(password);
                files.Install(image.Data, new byte[0]);
                // AES accepts a preamble of less than a page only once its salt is complete.
                if (files.Open("direct") != null && image.Data.Length < PAGE_SIZE) continue;
                files.Install(image.Data, empty.Length == 0 ? image.Wal : empty);
                files.Open("direct").Should().BeNull("a creation that ended at {0} bytes is repeated", image.Data.Length);
            }
        }

        [Theory]
        [InlineData("wal-secret")]
        [InlineData(null)]
        public void One_page_log_of_a_released_engine_is_kept(string password)
        {
            // Exactly as long as the preamble of an encrypted log.
            var page = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain-log.db").Skip(PAGE_SIZE).Take(PAGE_SIZE).ToArray();
            new BufferSlice(page, 0, PAGE_SIZE).ReadBool(BasePage.P_IS_CONFIRMED).Should().BeTrue();
            using var files = new Pair(password);
            foreach (var data in new[] { Crash(password, 2, true).Data, null })
            {
                files.Install(data, page);
                if (password == null) { files.RefusesTwice("direct"); continue; }
                files.Open("direct").Should().BeOfType<LiteException>().Which.Message.Should().Contain("not encrypted");
                files.AssertUnchanged();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void One_page_log_beside_an_encrypted_stream_is_kept(bool orphan)
        {
            var page = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain-log.db").Skip(PAGE_SIZE).Take(PAGE_SIZE).ToArray();
            using var data = new RecordingStream(orphan ? new byte[0] : Crash("wal-secret", 2, true).Data);
            using var log = new RecordingStream(page);
            Xunit.Record.Exception(() => new LiteEngine(Settings(data, log, "wal-secret", 4)).Dispose()).Should().BeOfType<LiteException>();
            log.ToArray().Should().Equal(page);
        }

        [Fact]
        public void Preamble_alone_beside_a_plain_data_file_opens()
        {
            using var files = new Pair(null);
            files.Install(Crash(null, 2, true).Data, Crash("wal-secret", 1).Wal.Take(PAGE_SIZE).ToArray());
            files.Values("direct").Should().Equal(Enumerable.Repeat(2, Documents));
        }

        [Fact]
        public void Released_engine_log_is_kept_for_its_commits_only()
        {
            var wal = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain-log.db");
            using var files = new Pair(null);
            files.Install(Crash(null, 2, true).Data, wal.Take(PAGE_SIZE).ToArray());
            files.Values("direct").Should().Equal(Enumerable.Repeat(2, Documents), "nothing in this log was confirmed");
            files.Install(Crash(null, 2, true).Data, new byte[PAGE_SIZE].Concat(wal).ToArray());
            files.RefusesTwice("direct");
        }

        [Fact]
        public void Interrupted_conversion_opens_and_other_commits_beside_its_records_are_kept()
        {
            var plain = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db");
            var wal = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain-log.db");
            using var data = new RecordingStream(plain);
            using var log = new RecordingStream(wal);
            var images = Record(data, log, () => new LiteEngine(Settings(data, log, null, 4)).Dispose());
            using var files = new Pair(null);
            foreach (var image in images)
            {
                files.Install(image.Data, image.Wal);
                files.Open("direct").Should().BeNull();
            }
            var published = images.First(x => x.Data[HeaderPage.P_FILE_VERSION] >= HeaderPage.CHECKSUM_FILE_VERSION && x.Wal.Length > 0);
            // The 5.x log with the footer of its checkpoint.
            var drained = images.Last(x => x.Wal.Length > wal.Length && x.Wal.Take(wal.Length).SequenceEqual(wal)).Wal;
            files.Install(published.Data, drained);
            files.RefusesTwice("direct");
            // The records of the conversion, then a commit of 5.x.
            files.Install(published.Data, published.Wal.Concat(wal.Skip(PAGE_SIZE).Take(PAGE_SIZE)).ToArray());
            files.RefusesTwice("direct");
        }

        [Fact]
        public void Rebuild_overwrites_a_leftover_log_of_its_own_candidate()
        {
            using var files = new Pair(null);
            files.Install(Crash(null, 2, true).Data, new byte[0]);
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(files.Filename), "test-temp-log.db"), Crash(null, 1).Wal);
            using (var db = files.Database("direct")) db.Rebuild();
            files.Values("direct").Should().Equal(Enumerable.Repeat(2, Documents));
        }
    }
}
