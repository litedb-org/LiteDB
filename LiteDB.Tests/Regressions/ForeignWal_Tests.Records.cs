using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Conversion records beside a first page that is not the one they replace.
    public partial class ForeignWal_Tests
    {
        // One log with prepared and one with sealed records of the plain released file.
        private static byte[][] PlainRecords(out byte[] plain)
        {
            plain = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db");
            var logs = LegacyRecords(plain, new byte[0], null, confirmed: true).Select(x => x.Wal)
                .GroupBy(x => HeaderJournal.Read(new MemoryStream(x)).Prepared).Select(x => x.First()).ToArray();
            logs.Should().HaveCount(2, "a prepared and a confirmed backup");
            return logs;
        }

        public static IEnumerable<object[]> FilesWithoutPlainHeader() =>
            from file in new[] { "v6", "5.x", "v4", "v4 encrypted" }
            from readOnly in new[] { false, true }
            select new object[] { file, readOnly };

        [Theory]
        [MemberData(nameof(FilesWithoutPlainHeader))]
        public void Conversion_records_do_not_replace_an_encrypted_or_v4_page(string file, bool readOnly)
        {
            // The password is missing, so the first page is not read as a header. It holds the salt of the file.
            var data = file switch
            {
                "v6" => Crash("wal-secret", 1).Data,
                "5.x" => ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "encrypted.db"),
                "v4" => File.ReadAllBytes(TestResource.GetPath("v4.db")),
                _ => File.ReadAllBytes(TestResource.GetPath("Issue_2494_EncryptedV4.db"))
            };
            using var files = new Pair(null);
            foreach (var wal in PlainRecords(out _))
            {
                files.Install(data, wal);
                files.RefusesTwice(readOnly ? "read-only" : "direct");
            }
        }

        [Theory]
        [InlineData(HeaderPage.P_FREE_EMPTY_PAGE_ID)]
        [InlineData(EnginePragmas.P_USER_VERSION)]
        [InlineData(HeaderPage.P_COLLECTIONS + 8)]
        [InlineData(PAGE_SIZE - 1)]
        public void Conversion_records_do_not_replace_the_header_of_another_copy_with_as_many_pages(int position)
        {
            using var files = new Pair(null);
            var records = PlainRecords(out var other);
            other[position] ^= 1;
            foreach (var wal in records)
            {
                files.Install(other, wal);
                files.RefusesTwice("direct");
                files.Open("direct").Message.Should().Contain("records of its conversion");
            }
        }

        [Fact]
        public void Header_that_a_released_checkpoint_copied_from_the_records_is_their_own()
        {
            using var files = new Pair(null);
            foreach (var wal in PlainRecords(out var plain))
            foreach (var record in Enumerable.Range(0, wal.Length / PAGE_SIZE).Where(x => wal[x * PAGE_SIZE + BasePage.P_PAGE_TYPE] == (byte)PageType.Header))
            {
                Buffer.BlockCopy(wal, record * PAGE_SIZE, plain, 0, PAGE_SIZE);
                files.Install(plain, wal);
                files.Open("direct").Should().BeNull();
            }
        }

        [Fact]
        public void Torn_header_of_the_conversion_is_repaired_from_its_records()
        {
            // The converted header arrived in part, and another part is blank.
            var plain = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db");
            var images = LegacyRecords(plain, new byte[0], null, confirmed: true);
            var converted = images.First(x => !x.Data.Take(PAGE_SIZE).SequenceEqual(plain.Take(PAGE_SIZE)));
            using var files = new Pair(null);
            for (var blank = 512; blank < PAGE_SIZE; blank += 512)
            {
                var data = (byte[])plain.Clone();
                Buffer.BlockCopy(converted.Data, 0, data, 0, 512);
                Array.Clear(data, blank, 512);
                files.Install(data, converted.Wal);
                files.Open("direct").Should().BeNull();
            }
        }

        [Fact]
        public void Commits_behind_the_records_do_not_excuse_another_number_of_pages()
        {
            var wal = PlainRecords(out var plain).Single(x => !HeaderJournal.Read(new MemoryStream(x)).Prepared);
            var commit = plain.Take(PAGE_SIZE).ToArray();
            var page = new BufferSlice(commit, 0, PAGE_SIZE);
            page.Write(2u, BasePage.P_TRANSACTION_ID);
            page.Write(true, BasePage.P_IS_CONFIRMED);
            page.Write(123, EnginePragmas.P_USER_VERSION);
            var log = wal.Concat(commit).ToArray();
            using var files = new Pair(null);
            files.Install(plain, log);
            using (var db = files.Database("direct")) db.UserVersion.Should().Be(123);

            var header = new BufferSlice(plain, 0, PAGE_SIZE);
            header.Write(header.ReadUInt32(HeaderPage.P_LAST_PAGE_ID) + 1, HeaderPage.P_LAST_PAGE_ID);
            files.Install(plain.Concat(new byte[PAGE_SIZE]).ToArray(), log);
            files.RefusesTwice("direct");
        }
    }
}
