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
                    error.Message.Should().Contain("its log is not encrypted").And.NotContain("would delete").And.Contain("'test-log.db'").And.Contain("move it to a safe place");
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

        [Theory]
        [InlineData(1u)]
        [InlineData(257u)]
        public void Plain_log_that_starts_like_an_encrypted_one_is_named(uint page)
        {
            var log = new Frames().Add(SaltA, 1, page, 1);
            using var files = new Pair("wal-secret");
            foreach (var data in new[] { Crash("wal-secret", 2, true).Data, null })
            {
                files.Install(data, log.Log.ToArray().Concat(new byte[2 * PAGE_SIZE - WalChecksum.FrameSize]).ToArray());
                files.Open("direct").Should().BeAssignableTo<LiteException>().Which.ErrorCode.Should().Be(LiteException.NOT_ENCRYPTED);
                files.AssertUnchanged();
            }
        }

        [Fact]
        public void Content_of_torn_frames_is_no_commit_of_a_released_engine()
        {
            // All trailers were lost. A 5.x log starts with a 5.x page, or its other pages are consistent.
            var content = LegacyPage(true, x => x.Write((ushort)1234, BasePage.P_NEXT_FREE_POSITION));
            var garbage = Enumerable.Repeat((byte)200, PAGE_SIZE).ToArray();
            Unreadable(garbage, content).Should().BeFalse();
            Unreadable(garbage, LegacyPage(true)).Should().BeTrue();
            Unreadable(LegacyPage(false), content).Should().BeTrue();
            // The salt of a trailer without its magic: a page that starts with 16 blank bytes.
            var salt = new byte[PAGE_SIZE];
            for (var i = 16; i < 24; i++) salt[i] = 7;
            Unreadable(garbage, salt).Should().BeFalse();
        }

        [Theory]
        [InlineData(null, 4)]
        [InlineData("wal-secret", 4)]
        [InlineData(null, 2)]
        public void Commit_in_reclaimed_slots_is_newer_than_the_frames_after_it(string password, int syncs)
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, password, syncs));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            for (var i = 0; i < 2; i++) { Write(db, 0); db.Checkpoint(); }
            var old = data.ToArray();
            Write(db, 0);
            db.Checkpoint();
            Write(db, 1);
            Write(db, 1);
            // The checkpoint beside the reader frees the first slots; the last commit takes them.
            BesideReader(db, () => { Write(db, 0); db.Checkpoint(); Write(db, 2); });
            var wal = Record(data, log, () => db.Checkpoint()).Last(x => x.Wal.Length > Preamble(password) &&
                HeaderJournal.Read(new MemoryStream(ConvertedWalFiles.Plaintext(x.Wal, password))) != null).Wal;
            var final = data.ToArray();
            var plain = ConvertedWalFiles.Plaintext(wal, password);
            var confirmed = Enumerable.Range(0, (plain.Length - HeaderJournal.Size) / WalChecksum.FrameSize)
                .Where(i => new BufferSlice(plain, i * WalChecksum.FrameSize, PAGE_SIZE).ReadBool(BasePage.P_IS_CONFIRMED)).ToArray();
            using var files = new Pair(password);
            // Any one torn frame, also the last confirmation: all was copied.
            for (var frame = 0; frame <= confirmed.Last(); frame++)
            {
                files.Install(final, Damage(wal, password, frame));
                files.Values("direct").Should().Equal(Enumerable.Repeat(2, Documents), "frame {0}", frame);
            }
            // Together with the record of the reclaimed slots, which the footer also names.
            var record = Enumerable.Range(0, confirmed.Last()).Last(i => BitConverter.ToUInt32(plain,
                i * WalChecksum.FrameSize + PAGE_SIZE + WalRetirement.RecordMarkerPosition) == WalRetirement.Magic);
            files.Install(final, Damage(Damage(wal, password, record), password, confirmed.Last()));
            files.Values("direct").Should().Equal(Enumerable.Repeat(2, Documents));
            // The confirmation of the commit that wrote what the older copy has. A later one replaced it.
            files.Install(old, Damage(wal, password, confirmed[confirmed.Length - 2]));
            files.RefusesTwice("direct");
        }

        [Fact]
        public void Log_that_goes_away_while_its_length_is_read_is_empty()
        {
            using var files = new Pair("wal-secret");
            files.Install(null, new byte[PAGE_SIZE]);
            var factory = new FileStreamFactory(files.LogName, "wal-secret", false, false, isLog: true);
            factory.BeforeReadFirstPage = () => File.Delete(files.LogName);
            factory.GetLength().Should().Be(0);
            files.Install(null, new byte[PAGE_SIZE]);
            factory.BeforeReadFirstPage = () => throw new DirectoryNotFoundException();
            factory.GetLength().Should().Be(0);
        }

        [Theory]
        [InlineData(PAGE_SIZE)]
        [InlineData(WalChecksum.FrameSize)]
        public void Plain_log_that_replaced_an_encrypted_one_is_not_empty(int length)
        {
            using var files = new Pair("wal-secret");
            files.Install(null, Crash("wal-secret", 1).Wal.Take(PAGE_SIZE).ToArray());
            var factory = new FileStreamFactory(files.LogName, "wal-secret", false, false, isLog: true);
            factory.GetLength().Should().Be(0);
            files.Install(null, Crash(null, 1).Wal.Take(length).ToArray());
            factory.GetLength().Should().Be(length);
        }

        [Fact]
        public void Close_keeps_a_plain_log_that_took_the_name_of_its_own()
        {
            // Windows does not let the name of an open log go.
            if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)) return;
            using var files = new Pair("wal-secret");
            var foreign = Crash(null, 1).Wal.Take(PAGE_SIZE).ToArray();
            // Opened with its own log, the engine has seen that this one is encrypted.
            var own = Crash("wal-secret", 1);
            files.Install(own.Data, own.Wal);
            using (var db = files.Database("direct"))
            {
                db.GetCollection("docs").Count().Should().Be(Documents);
                db.Checkpoint();
                File.Delete(files.LogName);
                File.WriteAllBytes(files.LogName, foreign);
            }
            Pair.Read(files.LogName).Should().Equal(foreign, "it can be the only copy of its commits");
        }

#if NET8_0_OR_GREATER
        [Theory]
        [InlineData("direct")]
        [InlineData("shared")]
        [InlineData("read-only")]
        public void Short_log_that_this_account_may_not_read_is_never_deleted(string connection)
        {
            if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var files = new Pair("wal-secret");
            foreach (var password in new[] { null, "wal-secret" })
            foreach (var length in new[] { PAGE_SIZE, WalChecksum.FrameSize, 2 * PAGE_SIZE })
            {
                files.Install(Crash("wal-secret", 2, true).Data, Crash(password, 1).Wal.Take(length).ToArray());
                File.SetUnixFileMode(files.LogName, UnixFileMode.None);
                // Only a read can go on (Shared opens read-only for it), beside a log that is empty when it is encrypted.
                if (connection != "direct" && length == PAGE_SIZE) files.Values(connection).Should().Equal(Enumerable.Repeat(2, Documents));
                else files.Open(connection).Should().BeOfType<UnauthorizedAccessException>();
                if (connection != "read-only")
                    FluentActions.Invoking(() => { using var db = files.Database(connection); Write(db, 3); }).Should().Throw<UnauthorizedAccessException>();
                File.SetUnixFileMode(files.LogName, mode);
                files.AssertUnchanged();
            }
        }
#endif

        [Theory]
        [InlineData(20, 1)]
        [InlineData(100, 16)]
        [InlineData(500, 1)]
        [InlineData(5000, 1)]
        [InlineData(512, PAGE_SIZE - 512)]
        public void Encrypted_log_with_damage_in_the_unused_part_of_its_first_page_is_kept(int start, int count)
        {
            var (data, wal) = Crash("wal-secret", 1);
            for (var i = start; i < start + count; i++) wal[i] ^= 0x5a;
            using var files = new Pair(null);
            foreach (var beside in new[] { null, Crash(null, 2, checkpoint: true).Data })
            {
                files.Install(beside, wal);
                files.RefusesTwice("direct");
            }
            using var own = new Pair("wal-secret");
            own.Install(data, wal);
            own.Values("direct").Should().Equal(Enumerable.Repeat(1, Documents), "nothing that is needed is damaged");
        }

        [Fact]
        public void Every_salt_of_an_encrypted_log_with_damage_is_recognized()
        {
            var random = new Random(2785);
            for (var run = 0; run < 5000; run++)
            {
                var log = new byte[2 * PAGE_SIZE];
                random.NextBytes(log);
                Array.Clear(log, 1 + ENCRYPTION_SALT_SIZE, PAGE_SIZE - 1 - ENCRYPTION_SALT_SIZE);
                for (var i = AesPreamble.CHECK_START; i < AesPreamble.CHECK_START + AesPreamble.CHECK_SIZE; i++) log[i] = (byte)random.Next(256);
                log[0] = 1;
                // Some salts look like the start of a page header.
                if (run % 2 == 0) log[BasePage.P_PAGE_TYPE] = (byte)random.Next(6);
                log[random.Next(PAGE_SIZE - 100) + 100] ^= 1;
                ForeignWal.IsEncrypted(new MemoryStream(log)).Should().BeTrue("run {0}", run);
            }
        }

        [Fact]
        public void Torn_plain_page_with_the_first_byte_of_an_encrypted_log_is_not_one()
        {
            // Each sector of a page that a power loss tore holds the new bytes, zeros, or what was there before.
            var wal = Crash(null, 1).Wal;
            var random = new Random(2785);
            var log = new byte[2 * PAGE_SIZE];
            var frames = wal.Length / WalChecksum.FrameSize;
            for (var run = 0; run < 5000; run++)
            {
                for (var sector = 0; sector < PAGE_SIZE; sector += 512)
                {
                    var source = random.Next(4);
                    if (source == 0) Array.Clear(log, sector, 512);
                    // The first sector starts a page, also an older one. The others can be from anywhere.
                    else Buffer.BlockCopy(wal, sector == 0 ? random.Next(frames) * WalChecksum.FrameSize : random.Next(wal.Length - 512), log, sector, 512);
                }
                log[0] = 1;
                ForeignWal.IsEncrypted(new MemoryStream(log)).Should().Be(log.Skip(1).Take(511).All(x => x == 0) &&
                    HeaderJournal.HasEncryptedPreamble(log), "run {0}", run);
            }
        }
    }
}
