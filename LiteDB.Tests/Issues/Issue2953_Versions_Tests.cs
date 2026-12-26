using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>Whole pages of a 5.x file that come from another time or another place.</summary>
    public class Issue2953_Versions_Tests
    {
        private const string Rows = DamagedLegacyFile.Rows;

        [Theory]
        [InlineData("index page", null)]
        [InlineData("index page", "secret")]
        [InlineData("page of another collection", null)]
        [InlineData("other documents", null)]
        public void A_page_in_the_log_with_the_number_of_another_costs_no_document(string content, string password)
        {
            var source = new DamagedLegacyFile();
            var victim = source.RowAddress(30).PageID;
            var page =
                content == "index page" ? source.Node(Rows, "name", "name-030").Position.PageID :
                content == "other documents" ? source.RowAddress(1).PageID :
                source.Nodes(DamagedLegacyFile.Others, "_id").First().DataBlock.PageID;
            page.Should().NotBe(victim);
            var bytes = source.Buffer(page).ToArray();
            new BufferSlice(bytes, 0, PAGE_SIZE).Write(victim, BasePage.P_PAGE_ID);

            var errors = Rebuild(source, password, Commit(bytes));

            errors.Should().Contain(x => x.StartsWith("Document 30 at ") && x.Contains("is kept from an older version of its page"));
        }

        [Fact]
        public void A_deleted_document_does_not_come_back_from_an_older_version()
        {
            var source = new DamagedLegacyFile();
            var victim = Enumerable.Range(1, DamagedLegacyFile.RowCount).First(x => source.RowAddress(x).Index < source.Page(source.RowAddress(x).PageID)[BasePage.P_HIGHEST_INDEX]);
            var address = source.RowAddress(victim);
            var deleted = source.Buffer(address.PageID).ToArray();
            Empty(new BufferSlice(deleted, 0, PAGE_SIZE), address.Index);
            var damaged = source.Buffer(source.Node(Rows, "name", DamagedLegacyFile.Row(victim)["name"]).Position.PageID).ToArray();
            new BufferSlice(damaged, 0, PAGE_SIZE).Write(address.PageID, BasePage.P_PAGE_ID);

            var errors = Rebuild(source, null, Commit(deleted).Concat(Commit(damaged)).ToArray(), victim);

            errors.Should().Contain(x => x.StartsWith($"Document {victim} at ") && x.Contains("is lost"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Documents_that_an_old_version_of_their_page_does_not_have_are_reported(bool unused)
        {
            var source = new DamagedLegacyFile();
            var victim = Enumerable.Range(1, DamagedLegacyFile.RowCount).First(x => source.RowAddress(x).Index < source.Page(source.RowAddress(x).PageID)[BasePage.P_HIGHEST_INDEX]);
            var address = source.RowAddress(victim);
            var page = source.Page(address.PageID);
            var lost = new[] { victim };

            if (unused)
            {
                // Before its first use the page was in the list of empty pages
                lost = source.RowsOnPage(address.PageID);
                page.Slice(PAGE_HEADER_SIZE, PAGE_SIZE - PAGE_HEADER_SIZE).Clear();
                page.Slice(BasePage.P_PAGE_TYPE, PAGE_HEADER_SIZE - BasePage.P_PAGE_TYPE).Clear();
                page.Write(uint.MaxValue, BasePage.P_PREV_PAGE_ID);
                page.Write(uint.MaxValue, BasePage.P_NEXT_PAGE_ID);
                page.Write(uint.MaxValue, BasePage.P_COL_ID);
                page.Write((ushort)PAGE_HEADER_SIZE, BasePage.P_NEXT_FREE_POSITION);
                page[BasePage.P_HIGHEST_INDEX] = byte.MaxValue;
            }
            else
            {
                Empty(page, address.Index);
            }

            var errors = Rebuild(source, null, new byte[0], lost);

            foreach (var id in lost) errors.Should().ContainSingle(x => x.StartsWith($"Document {id} at ") && x.Contains("is lost"));
        }

        [Fact]
        public void Changes_in_the_log_that_no_commit_reaches_are_reported()
        {
            var source = new DamagedLegacyFile();
            var page = source.Buffer(source.RowAddress(30).PageID).ToArray();
            var open = (byte[])page.Clone();
            new BufferSlice(open, 0, PAGE_SIZE).Write(9u, BasePage.P_TRANSACTION_ID);

            var errors = Rebuild(source, null, new byte[PAGE_SIZE].Concat(open).Concat(Commit(page)).Concat(new byte[PAGE_SIZE]).ToArray());

            errors.Should().HaveCount(2);
            errors.Should().ContainSingle(x => x.StartsWith("1 pages in the log are blank"));
            errors.Should().ContainSingle(x => x.StartsWith("Transaction 9 has no commit in the log"));
        }

        /// <summary>Rebuild the marked file with this log. Every other row must be as before.</summary>
        private static string[] Rebuild(DamagedLegacyFile source, string password, byte[] log, params int[] lost)
        {
            source.Header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            source.Save(file.Filename, password);
            if (log.Length > 0) Issue2953_Values_Tests.Save(FileHelper.GetLogFile(file.Filename), password, log);

            using var db = Issue2953_Tests.Open(file.Filename, password, ConnectionType.Direct, autoRebuild: true);

            db.GetCollection(Rows).FindAll().OrderBy(x => x["_id"].AsInt32).Select(x => x.ToString())
                .Should().Equal(Enumerable.Range(1, DamagedLegacyFile.RowCount).Except(lost).Select(x => DamagedLegacyFile.Row(x).ToString()));
            db.GetCollection(DamagedLegacyFile.Others).Count().Should().Be(DamagedLegacyFile.OtherCount);

            return db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).ToArray();
        }

        private static byte[] Commit(byte[] page)
        {
            var bytes = (byte[])page.Clone();
            new BufferSlice(bytes, 0, PAGE_SIZE).Write(1u, BasePage.P_TRANSACTION_ID);
            bytes[BasePage.P_IS_CONFIRMED] = 1;
            return bytes;
        }

        /// <summary>As a 5.x delete leaves the page.</summary>
        private static void Empty(BufferSlice page, byte index)
        {
            var length = page.ReadUInt16(BasePage.CalcLengthAddr(index));
            page.Write((ushort)0, BasePage.CalcPositionAddr(index));
            page.Write((ushort)0, BasePage.CalcLengthAddr(index));
            page[BasePage.P_ITEMS_COUNT]--;
            page.Write((ushort)(page.ReadUInt16(BasePage.P_USED_BYTES) - length), BasePage.P_USED_BYTES);
            page.Write((ushort)(page.ReadUInt16(BasePage.P_FRAGMENTED_BYTES) + length), BasePage.P_FRAGMENTED_BYTES);
        }
    }
}
