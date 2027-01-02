using System;
using System.Collections.Generic;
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

        [Fact]
        public void Deleted_documents_do_not_come_back_when_another_collection_uses_their_page()
        {
            var source = new DamagedLegacyFile();
            var address = source.RowAddress(1);
            var deleted = source.RowsOnPage(address.PageID);
            var empty = source.Buffer(address.PageID).ToArray();
            Clear(new BufferSlice(empty, 0, PAGE_SIZE));
            var used = source.Page(source.Pages(DamagedLegacyFile.Others, PageType.Data).Single()).ToArray();

            Rebuild(source, null, Commit(empty).Concat(Commit(used, address.PageID)).ToArray(), deleted);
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
                Clear(page);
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

        [Fact]
        public void A_page_in_the_place_of_another_never_moves_its_documents_there()
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                db.GetCollection("a").Insert(Enumerable.Range(1, 40).Select(x => Document(x, 'a', 700)));
                db.GetCollection("b").Insert(new[] { 1 }.Concat(Enumerable.Range(50, 40)).Select(x => Document(x, 'b', 700)));
            }, Collation.Default);
            // The first document of both pages has the _id 1 and the same slot
            var pages = Issue2953_Reports_Tests.DataPages(bytes).Where(x => System.Text.Encoding.ASCII.GetString(x.ToArray()).Contains("id-1\0")).ToArray();
            pages.Should().HaveCount(2);

            foreach (var page in pages)
            {
                var errors = RebuildAll(bytes, Commit(page.ToArray(), pages.Single(x => x != page).ReadUInt32(BasePage.P_PAGE_ID)), out var rows);

                rows.Keys.Count(x => x.StartsWith("a")).Should().Be(40);
                rows.Keys.Count(x => x.StartsWith("b")).Should().Be(41);
                errors.Should().Contain(x => x.StartsWith("Document 1 at ") && x.Contains("is kept from an older version of its page"));
            }
        }

        [Fact]
        public void A_page_in_the_place_of_another_never_mixes_two_documents()
        {
            // The end of each long document shares a page with others
            var bytes = Issue2953_Reports_Tests.Legacy(db => db.GetCollection("a").Insert(Enumerable.Range(1, 24)
                .Select(x => Document(x, (char)('a' + x), x % 2 == 0 ? 8400 : 900))), Collation.Default);
            var pages = Issue2953_Reports_Tests.DataPages(bytes);
            var shared = pages.Where(x => x[BasePage.P_ITEMS_COUNT] > 1).Select(x => x.ReadUInt32(BasePage.P_PAGE_ID)).ToArray();
            shared.Length.Should().BeGreaterThan(1);

            foreach (var source in pages)
            {
                foreach (var target in shared.Where(x => x != source.ReadUInt32(BasePage.P_PAGE_ID)))
                {
                    RebuildAll(bytes, Commit(source.ToArray(), target), out var rows);

                    rows.Should().HaveCount(24);
                }
            }
        }

        [Fact]
        public void An_empty_page_in_the_place_of_another_costs_no_document()
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db => db.GetCollection("a").Insert(Enumerable.Range(1, 40).Select(x => Document(x, 'a', 700))), Collation.Default);
            var empty = new BufferSlice(new byte[PAGE_SIZE], 0, PAGE_SIZE);
            Clear(empty);

            foreach (var page in Issue2953_Reports_Tests.DataPages(bytes))
            {
                RebuildAll(bytes, Commit(empty.ToArray(), page.ReadUInt32(BasePage.P_PAGE_ID)), out var rows)
                    .Should().Contain(x => x.Contains("is kept from an older version of its page"));

                rows.Should().HaveCount(40);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Two_versions_of_a_document_are_never_mixed(bool length)
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db => db.GetCollection("a").Insert(new[] { Document(1, 'p', 9000), Document(2, 'x', 300), Document(3, 'x', 300) }), Collation.Default);
            var updated = Issue2953_Reports_Tests.DataPages(bytes).Select(x => Replace(x.ToArray())).ToArray();
            updated.Should().HaveCount(2);
            var second = new BufferSlice(updated[1], 0, PAGE_SIZE);
            second[BasePage.P_ITEMS_COUNT].Should().Be(3);
            var slot = Enumerable.Range(0, 3).Select(x => length ? BasePage.CalcLengthAddr((byte)x) : BasePage.CalcPositionAddr((byte)x))
                .OrderByDescending(x => second.ReadUInt16(length ? x : x - 2)).First();
            second.Write((ushort)(second.ReadUInt16(slot) ^ (length ? 0x4000 : 0x2000)), slot);

            var log = updated.SelectMany(x => Commit(x)).ToArray();
            log[BasePage.P_IS_CONFIRMED] = 0;
            var errors = RebuildAll(bytes, log, out var rows, 'q');

            rows.Keys.Should().BeEquivalentTo("a2", "a3");
            errors.Should().ContainSingle(x => x.StartsWith("Document 1 at ") && x.Contains("is lost"));
        }

        [Theory]
        [InlineData("$.name")]
        [InlineData("UPPER($.name)")]
        public void A_last_page_beyond_the_size_limit_is_damage(string index)
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                db.GetCollection("a").Insert(Enumerable.Range(1, 40).Select(x => Document(x, 'a', 700)));
                db.GetCollection("a").EnsureIndex("i", index);
                db.Pragma(Pragmas.LIMIT_SIZE, 100_000_000);
            }, Collation.Default);
            bytes[HeaderPage.P_LAST_PAGE_ID + 1] ^= 0x40;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            Issue2953_Tests.AssertDamage(Record.Exception(() => Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct).Dispose()));

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            db.GetCollection("a").Count().Should().Be(40);
            db.GetCollection("a").Insert(Document(41, 'a', 9000));
        }

        private static byte[] Replace(byte[] page)
        {
            // Only the text: a number can have this byte too
            return page.Select((x, i) => x == 'p' && i > 0 && i < page.Length - 1 && (page[i - 1] == 'p' || page[i + 1] == 'p') ? (byte)'q' : x).ToArray();
        }

        internal static BsonDocument Document(int id, char letter, int length) =>
            new BsonDocument { ["_id"] = id, ["name"] = "id-" + id, ["v"] = new string(letter, length) };

        /// <summary>Rebuild a file with this log. Every document must be one that the file had, in its collection.</summary>
        internal static string[] RebuildAll(byte[] bytes, byte[] log, out Dictionary<string, string> rows, char updated = 'p', Action<byte[]> damage = null)
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);
            Func<LiteDatabase, Dictionary<string, string>> read = db => db.GetCollectionNames().Where(x => x.Length == 1)
                .SelectMany(x => db.GetCollection(x).FindAll().Select(y => new KeyValuePair<string, string>(x + y["_id"].AsInt32, y.ToString().Replace('p', updated)))).ToDictionary(x => x.Key, x => x.Value);
            Dictionary<string, string> before;
            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct)) before = read(db);

            var marked = (byte[])bytes.Clone();
            marked[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            damage?.Invoke(marked);
            File.WriteAllBytes(file.Filename, marked);
            if (log.Length > 0) File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), log);
            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            rows = read(rebuilt);
            foreach (var row in rows) before.Should().Contain(row.Key, row.Value);
            return rebuilt.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).ToArray();
        }

        internal static byte[] Commit(byte[] page, uint pageID)
        {
            new BufferSlice(page, 0, PAGE_SIZE).Write(pageID, BasePage.P_PAGE_ID);
            return Commit(page);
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

        internal static byte[] Commit(byte[] page)
        {
            var bytes = (byte[])page.Clone();
            new BufferSlice(bytes, 0, PAGE_SIZE).Write(1u, BasePage.P_TRANSACTION_ID);
            bytes[BasePage.P_IS_CONFIRMED] = 1;
            return bytes;
        }

        /// <summary>As 5.x writes an empty page.</summary>
        private static void Clear(BufferSlice page)
        {
            page.Slice(BasePage.P_PAGE_TYPE, PAGE_SIZE - BasePage.P_PAGE_TYPE).Clear();
            page.Write(uint.MaxValue, BasePage.P_PREV_PAGE_ID);
            page.Write(uint.MaxValue, BasePage.P_NEXT_PAGE_ID);
            page.Write(uint.MaxValue, BasePage.P_COL_ID);
            page.Write((ushort)PAGE_HEADER_SIZE, BasePage.P_NEXT_FREE_POSITION);
            page[BasePage.P_HIGHEST_INDEX] = byte.MaxValue;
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
