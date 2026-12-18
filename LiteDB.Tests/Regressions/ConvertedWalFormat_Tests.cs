using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Regressions
{
    [Trait("Category", "IoSafety")]
    public class ConvertedWalFormat_Tests
    {
        public static IEnumerable<object[]> DamageCases()
        {
            foreach (var password in new[] { null, "migration-power-loss" })
            foreach (var version in new byte[] { 8, 9 })
            foreach (var damage in new[] { "incomplete-page", "absent-trailer", "partial-trailer", "crc", "payload", "intact", "format" })
                yield return new object[] { password, version, damage };
        }

        // Deliberately mismatched pairs: restore/copy skew or loss of a synced header plus a
        // damaged modern WAL. This does not model an ordinary crash on sync-honoring storage.
        [Theory]
        [MemberData(nameof(DamageCases))]
        public void Damaged_modern_wal_beside_legacy_data_refuses_twice_without_mutation(string password, byte version, string damage)
        {
            using var files = new ConvertedWalFiles(password, version);
            var wal = files.Damage(damage);
            files.Install(files.Legacy, wal);
            foreach (var readOnly in new[] { false, true })
                AssertRefusedTwice(files, files.Legacy, wal, readOnly);
        }

        // Frames carry a random salt, and the first frame's trailer lands on legacy slot 1:
        // its CRC's low byte is P_PAGE_TYPE and a salt byte is P_IS_CONFIRMED. For about one
        // salt in 10923 that slot reads as an unconfirmed legacy page of a valid type, so
        // legacy replay alone accepted it once the first page's format marker was cleared.
        // This pins such a salt instead of drawing one.
        [Theory]
        [InlineData(null, (byte)8)]
        [InlineData(null, (byte)9)]
        [InlineData("migration-power-loss", (byte)8)]
        [InlineData("migration-power-loss", (byte)9)]
        public void Cleared_format_marker_is_refused_whatever_salt_the_first_trailer_carries(string password, byte version)
        {
            using var files = new ConvertedWalFiles(password, version);
            var wal = ConvertedWalFiles.Rewrite(files.Wal, password, bytes =>
            {
                ConvertedWalFiles.ResaltFirstFrameAsUnconfirmedLegacyPage(bytes);
                bytes[BasePage.P_PAGE_FORMAT] = PageChecksum.Legacy;
            });
            files.Install(files.Legacy, wal);
            foreach (var readOnly in new[] { false, true })
                AssertRefusedTwice(files, files.Legacy, wal, readOnly);
        }

        // Two faults: the marker is cleared and the first trailer is cut short. Once its magic
        // and position (its first 32 bytes) survive, the WAL is identified whatever the salt.
        [Theory]
        [InlineData(null, 32)]
        [InlineData(null, WalChecksum.MetadataSize - 1)]
        [InlineData("migration-power-loss", 32)]
        [InlineData("migration-power-loss", WalChecksum.MetadataSize - 1)]
        public void Cleared_format_marker_is_refused_with_a_truncated_first_trailer(string password, int trailerBytes)
        {
            using var files = new ConvertedWalFiles(password);
            var wal = ConvertedWalFiles.Rewrite(files.Wal, password, bytes => bytes[BasePage.P_PAGE_FORMAT] = PageChecksum.Legacy)
                .Take((password == null ? 0 : Constants.PAGE_SIZE) + Constants.PAGE_SIZE + trailerBytes).ToArray();
            files.Install(files.Legacy, wal);
            foreach (var readOnly in new[] { false, true })
                AssertRefusedTwice(files, files.Legacy, wal, readOnly);
        }

        [Theory]
        [InlineData(null, 0xA5)]
        [InlineData(null, 0xFF)]
        [InlineData("migration-power-loss", 0xA5)]
        [InlineData("migration-power-loss", 0xFF)]
        public void First_page_header_alone_identifies_a_nonlegacy_wal(string password, byte marker)
        {
            using var files = new ConvertedWalFiles(password);
            var wal = ConvertedWalFiles.Rewrite(files.Wal, password, bytes => bytes[BasePage.P_PAGE_FORMAT] = marker)
                .Take((password == null ? 0 : Constants.PAGE_SIZE) + BasePage.P_PAGE_FORMAT + 1).ToArray();
            files.Install(files.Legacy, wal);
            AssertRefusedTwice(files, files.Legacy, wal, false);
        }

        [Theory]
        [InlineData(17)]
        [InlineData(31)]
        [InlineData(4096)]
        [InlineData(8191)]
        public void Incomplete_encrypted_preamble_does_not_hide_legacy_data(int length)
        {
            using var files = new ConvertedWalFiles("migration-power-loss");
            var expected = ReadRows(files);
            files.Install(files.Legacy, files.Wal.Take(length).ToArray());
            for (var attempt = 0; attempt < 2; attempt++)
                ReadRows(files).Should().Equal(expected);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("migration-power-loss")]
        public void Matching_modern_header_still_opens_with_a_truncated_first_frame(string password)
        {
            using var files = new ConvertedWalFiles(password);
            var expected = ReadRows(files);
            foreach (var damage in new[] { "incomplete-page", "absent-trailer", "partial-trailer" })
            {
                files.Install(files.Modern, files.Damage(damage));
                for (var attempt = 0; attempt < 2; attempt++)
                    ReadRows(files).Should().Equal(expected);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Genuine_5_0_21_wal_recovers_both_rows_and_reopens(string password)
        {
            using var file = new TempFile();
            var log = FileHelper.GetLogFile(file.Filename);
            var name = password == null ? "plain" : "encrypted";
            var data = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", name + ".db");
            var wal = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", name + "-log.db");
            var plainData = ConvertedWalFiles.Plaintext(data, password);
            plainData[HeaderPage.P_FILE_VERSION].Should().Be(8);
            var plainWal = ConvertedWalFiles.Plaintext(wal, password);
            plainWal.Length.Should().BeGreaterThan(0);
            plainWal[BasePage.P_PAGE_FORMAT].Should().Be(PageChecksum.Legacy);
            try
            {
                // Independent control proves row 2 is WAL-only in the released-writer image.
                File.WriteAllBytes(file.Filename, data);
                using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password }))
                    db.GetCollection("rows").FindAll().Select(x => x.ToString()).Should()
                        .Equal(new BsonDocument { ["_id"] = 1, ["value"] = 7 }.ToString());
                File.WriteAllBytes(file.Filename, data);
                File.WriteAllBytes(log, wal);
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password });
                    db.GetCollection("rows").FindAll().OrderBy(x => x["_id"]).Select(x => x.ToString()).Should().Equal(
                        new BsonDocument { ["_id"] = 1, ["value"] = 7 }.ToString(),
                        new BsonDocument { ["_id"] = 2, ["value"] = 8 }.ToString());
                }
            }
            finally { File.Delete(log); }
        }

        // Positive control for the trailer check on short logs: a released 5.0.21 writer's WAL
        // torn inside its second slot still carries a legacy page header there, never a trailer.
        [Theory]
        [InlineData(null, 32)]
        [InlineData(null, WalChecksum.MetadataSize - 1)]
        [InlineData(null, Constants.PAGE_SIZE - 1)]
        [InlineData("wal-secret", 32)]
        [InlineData("wal-secret", WalChecksum.MetadataSize - 1)]
        [InlineData("wal-secret", Constants.PAGE_SIZE - 1)]
        public void Genuine_5_0_21_wal_torn_in_its_second_slot_still_opens(string password, int slotBytes)
        {
            using var file = new TempFile();
            var log = FileHelper.GetLogFile(file.Filename);
            var name = password == null ? "plain" : "encrypted";
            var data = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", name + ".db");
            var wal = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", name + "-log.db");
            var preamble = password == null ? 0 : Constants.PAGE_SIZE;
            wal.Length.Should().Be(preamble + 2 * Constants.PAGE_SIZE);
            var torn = wal.Take(preamble + Constants.PAGE_SIZE + slotBytes).ToArray();
            var slot1 = ConvertedWalFiles.Plaintext(wal, password).Skip(Constants.PAGE_SIZE).Take(WalChecksum.MetadataSize).ToArray();
            BitConverter.ToUInt16(slot1, BasePage.P_NEXT_FREE_POSITION).Should().BeGreaterOrEqualTo(Constants.PAGE_HEADER_SIZE);
            try
            {
                File.WriteAllBytes(file.Filename, data);
                File.WriteAllBytes(log, torn);
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password });
                    db.GetCollection("rows").FindAll().OrderBy(x => x["_id"]).Select(x => x.ToString()).Should().Equal(
                        new BsonDocument { ["_id"] = 1, ["value"] = 7 }.ToString());
                }
            }
            finally { File.Delete(log); }
        }

        [Theory]
        [InlineData(0xA5)]
        [InlineData(0xFF)]
        public void Later_nonlegacy_committed_page_is_not_admitted_to_legacy_replay(byte marker)
        {
            using var files = new ConvertedWalFiles(null);
            var legacyWal = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain-log.db");
            var page = new byte[Constants.PAGE_SIZE];
            BitConverter.GetBytes(3u).CopyTo(page, BasePage.P_PAGE_ID);
            page[BasePage.P_PAGE_TYPE] = (byte)PageType.Data;
            page[BasePage.P_PAGE_FORMAT] = marker;
            page[BasePage.P_IS_CONFIRMED] = 1;
            BitConverter.GetBytes(0x7FFF0000u).CopyTo(page, BasePage.P_TRANSACTION_ID);
            var wal = legacyWal.Concat(page).ToArray();
            var data = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db");
            files.Install(data, wal);
            AssertRefusedTwice(files, data, wal, false);
        }

        // A peer process may checkpoint and delete the log between the length check and the
        // inspection open. Dev never opened a log this short there: the open proceeded as if
        // the log were absent. Inspection must not turn that into a raw file-system error.
        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData("migration-power-loss", false)]
        [InlineData("migration-power-loss", true)]
        public void Short_wal_deleted_before_inspection_opens_as_a_missing_wal(string password, bool readOnly)
        {
            using var files = new ConvertedWalFiles(password);
            var tail = password == null
                ? new byte[96]
                : ConvertedWalFiles.Rewrite(files.Wal, password, bytes => Array.Clear(bytes, 0, bytes.Length))
                    .Take(Constants.PAGE_SIZE + 96).ToArray();
            File.WriteAllBytes(files.Filename, files.Legacy);
            File.Delete(files.LogName);
            var expected = ReadRows(files);
            expected.Should().NotBeEmpty();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                files.Install(files.Legacy, tail);
                var removed = 0;
                var settings = new EngineSettings
                {
                    Filename = files.Filename, Password = password, ReadOnly = readOnly, LegacyIndexScan = readOnly,
                    BeforeLogValidationOpen = () => { removed++; File.Delete(files.LogName); }
                };
                using (var db = new LiteDatabase(new LiteEngine(settings)))
                    db.GetCollection("rows").FindAll().OrderBy(x => x["_id"]).Select(x => x.ToString())
                        .Should().Equal(expected);
                removed.Should().Be(1, "the short log reaches format inspection exactly once");
                if (readOnly) File.ReadAllBytes(files.Filename).Should().Equal(files.Legacy);
            }
        }

        private static string[] ReadRows(ConvertedWalFiles files)
        {
            using var db = files.Open();
            return db.GetCollection("rows").FindAll().OrderBy(x => x["_id"]).Select(x => x.ToString()).ToArray();
        }

        private static void AssertRefusedTwice(ConvertedWalFiles files, byte[] data, byte[] wal, bool readOnly)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Action open = () => files.Open(readOnly).Dispose();
                open.Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INVALID_DATABASE)
                    .WithMessage("*log*data file*");
                File.ReadAllBytes(files.Filename).Should().Equal(data);
                File.Exists(files.LogName).Should().BeTrue("recovery evidence must survive refusal and cleanup");
                File.ReadAllBytes(files.LogName).Should().Equal(wal);
            }
        }
    }
}
