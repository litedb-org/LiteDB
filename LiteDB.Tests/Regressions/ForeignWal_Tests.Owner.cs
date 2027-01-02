using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // What tells the header of another copy from one that an interrupted conversion or checkpoint left.
    public partial class ForeignWal_Tests
    {
        /// <summary>A 5.x file and the records of a checkpoint of its log, whose header has the same number of pages.</summary>
        private static (byte[] Data, byte[] Wal) DrainOfTheSameSize()
        {
            var data = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-plain.db");
            var log = data.Take(40 * PAGE_SIZE).ToArray();
            for (var i = 0; i < 40; i++)
            {
                // Pages 1 to 39, and the header with the confirmation.
                var number = (i + 1) % 40;
                Buffer.BlockCopy(data, number * PAGE_SIZE, log, i * PAGE_SIZE, PAGE_SIZE);
                var page = new BufferSlice(log, i * PAGE_SIZE, PAGE_SIZE);
                page.Write(2u, BasePage.P_TRANSACTION_ID);
                page.Write(number == 0, BasePage.P_IS_CONFIRMED);
                if (number == 0) page.Write(41, EnginePragmas.P_USER_VERSION);
            }
            return LegacyRecords(data, log, null, confirmed: false).First();
        }

        [Fact]
        public void Damaged_header_of_a_converted_copy_is_not_repaired_from_an_older_drained_log()
        {
            var (data, wal) = DrainOfTheSameSize();
            using var files = new Pair(null);
            files.Install(data, wal);
            using (var db = files.Database("direct")) { db.Checkpoint(); db.UserVersion = 777; }
            var converted = Pair.Read(files.Filename);
            Buffer.BlockCopy(data, HeaderPage.P_LAST_PAGE_ID, converted, HeaderPage.P_LAST_PAGE_ID, 4);
            converted[BasePage.P_TRANSACTION_ID] ^= 1;
            files.Install(converted, wal);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain("does not belong to this data file");
        }

        [Fact]
        public void Damaged_converted_header_of_another_copy_is_not_replaced_by_records_with_a_5x_commit_behind_them()
        {
            var wal = PlainRecords(out var plain).Single(x => !HeaderJournal.Read(new MemoryStream(x)).Prepared);
            var commit = plain.Take(PAGE_SIZE).ToArray();
            var page = new BufferSlice(commit, 0, PAGE_SIZE);
            page.Write(2u, BasePage.P_TRANSACTION_ID);
            page.Write(true, BasePage.P_IS_CONFIRMED);
            wal = wal.Concat(commit).ToArray();
            HeaderJournal.Read(new MemoryStream(wal)).FooterBytes.Should().Be(0, "commits of 5.x follow the records");
            PlainConversion(out _, out var converted);
            // This breaks the checksum, too.
            new BufferSlice(converted, 0, PAGE_SIZE).Write(777, EnginePragmas.P_USER_VERSION);
            using var files = new Pair(null);
            files.Install(converted, wal);
            files.RefusesTwice("direct");
        }

        [Fact]
        public void Released_version_in_the_header_names_no_other_copy()
        {
            using var files = new Pair(null);
            foreach (var wal in PlainRecords(out var data))
            {
                data[HeaderPage.P_FILE_VERSION] = HeaderPage.VECTOR_FILE_VERSION;
                files.Install(data, wal);
                files.Open("direct").Should().BeNull();
            }
        }

        [Fact]
        public void Bytes_of_other_pages_in_the_log_do_not_explain_a_header()
        {
            var (data, wal) = DrainOfTheSameSize();
            // The free list of another copy: some data page of the log has the same byte at that offset.
            const int field = HeaderPage.P_FREE_EMPTY_PAGE_ID;
            var value = Enumerable.Range(0, wal.Length / PAGE_SIZE).Where(x => wal[x * PAGE_SIZE + BasePage.P_PAGE_TYPE] != (byte)PageType.Header)
                .Select(x => wal[x * PAGE_SIZE + field]).First(x => x != data[field]);
            data[field] = value;
            using var files = new Pair(null);
            files.Install(data, wal);
            files.RefusesTwice("direct");
        }
    }
}
