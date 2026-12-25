using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Logs that look like something harmless.
    public partial class ForeignWal_Tests
    {
        [Theory]
        [MemberData(nameof(Passwords))]
        public void Content_of_a_page_that_looks_like_a_footer_hides_no_commit(string password)
        {
            // The document repeats the 16 bytes that identify the footer of a log at this position.
            const long FooterMagic = 0x314C4E524A42444C;
            const long position = 24 * PAGE_SIZE;
            var binary = new byte[7000];
            for (var i = 0; i + 16 <= binary.Length; i += 16)
            {
                BitConverter.GetBytes(FooterMagic).CopyTo(binary, i);
                BitConverter.GetBytes(position).CopyTo(binary, i + 8);
            }
            // The offset of the document in its page has to fit the 16 bytes.
            var hits = 0;
            using var files = new Pair(password);
            for (var shift = 0; shift < 16 && hits == 0; shift++)
            {
                var document = new BsonDocument { ["_id"] = 1, ["a"] = new string('z', 1 + shift), ["b"] = binary };
                byte[] old, wal;
                using (var source = new Pair(password))
                using (var db = source.Database("direct"))
                {
                    db.CheckpointSize = 0;
                    Write(db, 0);
                    db.GetCollection("binary").Insert(document);
                    db.Checkpoint();
                    old = Pair.Read(source.Filename);
                    db.Checkpoint();
                    db.GetCollection("binary").Update(document);
                    db.Checkpoint();
                    for (var i = 0; i < 40; i++) db.GetCollection("binary").Update(document);
                    Write(db, 9);
                    wal = Pair.Read(source.LogName);
                }
                var plain = ConvertedWalFiles.Plaintext(wal, password);
                if (BitConverter.ToInt64(plain, (int)position + PAGE_SIZE + 132) != FooterMagic ||
                    BitConverter.ToInt64(plain, (int)position + PAGE_SIZE + 140) != position) continue;
                hits++;
                HeaderJournal.FindFooter(new MemoryStream(plain)).Should().BeNull();
                files.Install(old, wal);
                foreach (var connection in Connections) files.RefusesTwice(connection);
            }
            hits.Should().Be(1);
        }

        [Fact]
        public void Older_version_without_a_confirmation_excuses_no_newer_intact_commit()
        {
            // The torn confirmation belongs to a commit that a later one replaced as a whole.
            var log = new Frames();
            for (var value = 1; value <= 2; value++)
            for (var page = 1u; page <= 6; page++) log.Add(SaltA, (uint)value, page, (byte)value, confirmed: page == 6);
            log.Tear(5);
            var footer = log.Footer(SaltA);
            log.Beside(footer, 1, 1, 1, 1, 1, 1).Should().Be(Missing);
            log.Beside(footer, 2, 2, 2, 2, 2, 2).Should().Be(Obsoleted);
        }

        [Theory]
        [InlineData(PAGE_SIZE)]
        [InlineData(PAGE_SIZE + 1)]
        [InlineData(WalChecksum.FrameSize)]
        [InlineData(2 * PAGE_SIZE - 1)]
        [InlineData(2 * PAGE_SIZE)]
        [InlineData(5 * PAGE_SIZE)]
        public void Plain_log_beside_an_encrypted_database_is_kept_and_named(int length)
        {
            var wal = Crash(null, 1).Wal.Take(length).ToArray();
            using var files = new Pair("wal-secret");
            foreach (var data in new[] { Crash("wal-secret", 2, true).Data, null })
            foreach (var connection in Connections)
            {
                if (data == null && connection == "read-only") continue;
                files.Install(data, wal);
                for (var i = 0; i < 2; i++)
                {
                    var error = files.Open(connection).Should().BeAssignableTo<LiteException>().Subject;
                    error.ErrorCode.Should().Be(LiteException.NOT_ENCRYPTED);
                    error.Message.Should().Contain("its log is not encrypted").And.Contain("'test-log.db'").And.Contain("move the log to a safe place");
                    files.AssertUnchanged();
                }
            }
            using var log = new MemoryStream(wal);
            new StreamFactory(log, "wal-secret", isLog: true).GetLength().Should().Be(length < 2 * PAGE_SIZE ? length : length - PAGE_SIZE);
        }

        [Fact]
        public void Records_of_the_conversion_of_another_database_are_named()
        {
            var plain = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db");
            using var data = new RecordingStream(plain);
            using var log = new RecordingStream();
            var images = Record(data, log, () => new LiteEngine(Settings(data, log, null, 4)).Dispose());
            using var files = new Pair(null);
            files.Install(Crash(null, 2, true).Data, images.First(x => x.Wal.Length == 2 * PAGE_SIZE).Wal);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain("records of its conversion");
        }

        [Fact]
        public void Torn_frames_behind_a_blank_one_show_a_converted_log()
        {
            var wal = Crash(null, 1).Wal;
            Array.Clear(wal, 0, WalChecksum.FrameSize);
            for (var i = 1; (i + 1) * WalChecksum.FrameSize <= wal.Length; i++) wal[i * WalChecksum.FrameSize + 100] ^= 1;
            using var files = new Pair(null);
            files.Install(ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db"), wal);
            files.RefusesTwice("direct");
        }

#if NET8_0_OR_GREATER
        [Theory]
        [InlineData("direct")]
        [InlineData("read-only")]
        public void Empty_encrypted_log_that_this_account_may_not_read_does_not_stop_a_reader(string connection)
        {
            if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
            using var files = new Pair("wal-secret");
            files.Install(Crash("wal-secret", 2, true).Data, Crash("wal-secret", 1).Wal.Take(PAGE_SIZE).ToArray());
            File.SetUnixFileMode(files.LogName, UnixFileMode.None);
            files.Values(connection).Should().Equal(Enumerable.Repeat(2, Documents));
        }
#endif
    }
}
