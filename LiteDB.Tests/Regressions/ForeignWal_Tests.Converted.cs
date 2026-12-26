using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    public partial class ForeignWal_Tests
    {
        // The records of the plain file, and the header that the conversion then writes.
        private static byte[] PlainConversion(out byte[] plain, out byte[] converted)
        {
            var original = plain = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db");
            var image = LegacyRecords(plain, new byte[0], null, confirmed: true)
                .First(x => !x.Data.Take(PAGE_SIZE).SequenceEqual(original.Take(PAGE_SIZE)));
            converted = image.Data;
            return image.Wal;
        }

        [Fact]
        public void Each_block_of_the_converted_header_that_arrived_alone_is_its_own()
        {
            var wal = PlainConversion(out var plain, out var converted);
            using var files = new Pair(null);
            var changed = 0;
            for (var block = 0; block < PAGE_SIZE; block += 16)
            {
                var data = (byte[])plain.Clone();
                Buffer.BlockCopy(converted, block, data, block, 16);
                if (data.SequenceEqual(plain)) continue;
                changed++;
                files.Install(data, wal);
                files.Open("direct").Should().BeNull("block {0} is of the conversion", block);
            }
            changed.Should().BeGreaterThan(2);
        }

        [Theory]
        [InlineData(BasePage.P_PAGE_FORMAT / 16 * 16)]
        [InlineData(HeaderPage.P_FILE_VERSION / 16 * 16)]
        [InlineData(WalChecksum.SaltPosition / 16 * 16)]
        public void Blank_content_beside_a_part_of_the_converted_header_is_repaired(int block)
        {
            var wal = PlainConversion(out var plain, out var converted);
            var data = (byte[])plain.Clone();
            Buffer.BlockCopy(converted, block, data, block, 16);
            // The names of the collections: content, unlike what follows the first sector of this small file.
            data.Skip(HeaderPage.P_COLLECTIONS).Take(32).Should().Contain(x => x != 0);
            Array.Clear(data, HeaderPage.P_COLLECTIONS, 32);
            using var files = new Pair(null);
            files.Install(data, wal);
            files.Open("direct").Should().BeNull();
            using var db = files.Database("direct");
            db.GetCollectionNames().Should().NotBeEmpty();
        }

        [Fact]
        public void Conversion_records_do_not_replace_the_header_of_a_copy_that_got_the_vector_version()
        {
            using var files = new Pair(null);
            foreach (var wal in PlainRecords(out var other))
            {
                other[HeaderPage.P_FILE_VERSION] = HeaderPage.VECTOR_FILE_VERSION;
                new BufferSlice(other, 0, PAGE_SIZE).Write(777, EnginePragmas.P_USER_VERSION);
                files.Install(other, wal);
                files.RefusesTwice("direct");
            }
        }

        [Fact]
        public void Damage_mark_on_another_copy_does_not_make_conversion_records_its_own()
        {
            // A released engine sets the mark, so it does not show that the conversion wrote this header.
            using var files = new Pair(null);
            foreach (var wal in PlainRecords(out var plain))
            {
                plain[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
                var other = (byte[])plain.Clone();
                new BufferSlice(other, 0, PAGE_SIZE).Write(777, EnginePragmas.P_USER_VERSION);
                files.Install(other, wal);
                files.RefusesTwice("direct");
                files.Install(plain, wal);
                files.Open("direct").Should().BeNull("only the mark differs");
            }
        }

        // Interrupted right before and right after the checkpoint of a released log replaced the header.
        private static ((byte[] Data, byte[] Wal) Before, byte[] Copied) Drain(string password)
        {
            var name = password == null ? "plain" : "encrypted";
            var data = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", name + ".db");
            var images = LegacyRecords(data, ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", name + "-log.db"), password, confirmed: false);
            byte[] Header((byte[] Data, byte[] Wal) image) => image.Data.Skip(Preamble(password)).Take(PAGE_SIZE).ToArray();
            var after = images.FindIndex(x => !Header(x).SequenceEqual(Header(images[0])));
            after.Should().BeGreaterThan(0);
            return (images[after - 1], images[after].Data);
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Header_that_tore_while_a_released_log_was_copied_is_replaced(string password)
        {
            // Within an AES block, a tear leaves garbage in all its fields, also in the time of the creation.
            var (before, copied) = Drain(password);
            var start = Preamble(password);
            using var files = new Pair(password);
            foreach (var length in new[] { 20, 62, 64, 65, 66, 70, 75, 79, 80, 100, 195, 200, 512, 4096 })
            {
                var data = (byte[])before.Data.Clone();
                Buffer.BlockCopy(copied, start, data, start, length);
                files.Install(data, before.Wal);
                files.Open("direct").Should().BeNull("torn after {0} bytes", length);
            }
        }

        [Theory]
        [InlineData(null, HeaderPage.P_LAST_PAGE_ID)]
        [InlineData(null, EnginePragmas.P_USER_VERSION)]
        [InlineData(null, HeaderPage.P_COLLECTIONS + 8)]
        [InlineData("wal-secret", HeaderPage.P_LAST_PAGE_ID)]
        [InlineData("wal-secret", EnginePragmas.P_USER_VERSION)]
        public void Header_of_another_copy_is_not_replaced_by_a_released_log_with_a_footer(string password, int position)
        {
            var (before, copied) = Drain(password);
            using var files = new Pair(password);
            foreach (var data in new[] { before.Data, copied })
            {
                var plain = ConvertedWalFiles.Plaintext(data, password);
                plain[position + 1] ^= 0x55;
                using var other = new MemoryStream();
                Encrypt(other, plain, password);
                files.Install(other.ToArray(), before.Wal);
                files.RefusesTwice("direct");
            }
        }

        [Fact]
        public void Commits_behind_the_records_do_not_replace_the_header_of_another_copy()
        {
            // As many pages, but another user version.
            var wal = PlainRecords(out var plain).Single(x => !HeaderJournal.Read(new MemoryStream(x)).Prepared);
            var commit = plain.Take(PAGE_SIZE).ToArray();
            var page = new BufferSlice(commit, 0, PAGE_SIZE);
            page.Write(2u, BasePage.P_TRANSACTION_ID);
            page.Write(true, BasePage.P_IS_CONFIRMED);
            page.Write(123, EnginePragmas.P_USER_VERSION);
            new BufferSlice(plain, 0, PAGE_SIZE).Write(77, EnginePragmas.P_USER_VERSION);
            using var files = new Pair(null);
            files.Install(plain, wal.Concat(commit).ToArray());
            files.RefusesTwice("direct");
        }
    }
}
