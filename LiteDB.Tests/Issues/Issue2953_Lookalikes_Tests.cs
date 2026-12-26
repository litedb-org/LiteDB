using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>One damaged field that makes an intact page or document look like another one.</summary>
    public class Issue2953_Lookalikes_Tests
    {
        [Fact]
        public void A_damaged_key_costs_no_other_document_that_the_log_changed()
        {
            // The end of each long document shares a page with others
            byte[] Create(char letter) => Issue2953_Reports_Tests.Legacy(db => db.GetCollection("a").Insert(Enumerable.Range(1, 16)
                .Select(x => Issue2953_Versions_Tests.Document(x, letter, x % 2 == 0 ? 8400 : 900))), Collation.Default);

            var bytes = Create('y');
            // The old version of every page, and then the current one
            var log = Issue2953_Reports_Tests.DataPages(Create('x')).Concat(Issue2953_Reports_Tests.DataPages(bytes))
                .SelectMany(x => Issue2953_Versions_Tests.Commit(x.ToArray())).ToArray();
            var continuations = Issue2953_Reports_Tests.DataPages(bytes).SelectMany(page => Enumerable.Range(0, page[BasePage.P_HIGHEST_INDEX] + 1)
                .Where(x => page[page.ReadUInt16(BasePage.CalcPositionAddr((byte)x))] == 1)
                .Select(x => new PageAddress(page.ReadUInt32(BasePage.P_PAGE_ID), (byte)x))).ToArray();
            continuations.Should().HaveCount(8);

            for (var id = 1; id <= 16; id++)
            {
                for (var i = id % 3; i < continuations.Length; i += 3)
                {
                    // The address of its document in the node
                    Issue2953_Versions_Tests.RebuildAll(bytes, log, out var rows, damage: x => PrimaryNode(x, id).Write(continuations[i], 2));

                    rows.Should().HaveCount(16);
                }
            }
        }

        [Fact]
        public void A_page_in_the_place_of_another_never_moves_to_a_collection_with_the_same_ids()
        {
            var bytes = Twins();
            var pages = Issue2953_Reports_Tests.DataPages(bytes);
            var half = pages.Length / 2;

            // Both collections have the same _ids in the same slots
            for (var i = 0; i < pages.Length; i++)
            {
                var target = pages[(i + half) % pages.Length];
                target[BasePage.P_ITEMS_COUNT].Should().Be(pages[i][BasePage.P_ITEMS_COUNT]);

                var errors = Issue2953_Versions_Tests.RebuildAll(bytes, Issue2953_Versions_Tests.Commit(pages[i].ToArray(), target.ReadUInt32(BasePage.P_PAGE_ID)), out var rows);

                rows.Should().HaveCount(80);
                errors.Should().Contain(x => x.Contains("is kept from an older version of its page"));
            }
        }

        [Theory]
        [InlineData("some")]
        [InlineData("all")]
        [InlineData("deleted")]
        [InlineData("inserted again")]
        [InlineData("dropped")]
        public void A_page_in_the_place_of_another_does_not_move_when_a_later_commit_changed_its_documents(string change)
        {
            var before = Issue2953_Reports_Tests.DataPages(Twins());
            var after = Twins(db =>
            {
                if (change == "dropped") db.DropCollection("b");
                else if (change == "some" || change == "all")
                {
                    db.GetCollection("b").Delete(3);
                    foreach (var id in Enumerable.Range(1, change == "all" ? 40 : 1).Where(x => x != 3)) db.GetCollection("b").Update(Issue2953_Versions_Tests.Document(id, 'c', 700));
                }
                else
                {
                    db.GetCollection("b").DeleteAll();
                    if (change == "inserted again") db.GetCollection("b").Insert(Enumerable.Range(1, 40).Reverse().Select(x => Issue2953_Versions_Tests.Document(x, 'c', 700)));
                }
            });
            var half = before.Length / 2;
            var log = Issue2953_Versions_Tests.Commit(before[half].ToArray(), before[0].ReadUInt32(BasePage.P_PAGE_ID))
                .Concat(Issue2953_Versions_Tests.Commit(after.Skip(before[half].Offset).Take(PAGE_SIZE).ToArray())).ToArray();
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            after[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            Buffer.BlockCopy(before[half].Array, before[half].Offset, after, before[half].Offset, PAGE_SIZE);
            File.WriteAllBytes(file.Filename, after);
            File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), log);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);

            db.GetCollection("a").FindAll().Select(x => x["v"].AsString[0]).Should().Equal(Enumerable.Repeat('a', 40));
            var expected = change == "inserted again" ? Enumerable.Range(1, 40) : change == "some" || change == "all" ? Enumerable.Range(1, 40).Where(x => x != 3) : null;
            if (expected != null) db.GetCollection("b").FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x).Should().Equal(expected);
            db.GetCollection("_rebuild_errors").Count().Should().BeGreaterThan(0);
        }

        [Fact]
        public void A_page_with_the_number_of_no_collection_moves_back()
        {
            byte[] Create(char letter) => Issue2953_Reports_Tests.Legacy(db =>
                db.GetCollection("a").Insert(Enumerable.Range(1, 2).Select(x => Issue2953_Versions_Tests.Document(x, letter, 2500))), Collation.Default);
            // The last commit changed every document of the page
            var bytes = Create('z');
            var page = Issue2953_Reports_Tests.DataPages(bytes).Single();
            var old = Issue2953_Reports_Tests.DataPages(Create('a')).Single();

            for (var bit = 0; bit < 32; bit++)
            {
                var log = Issue2953_Versions_Tests.Commit(page.ToArray());
                log[BasePage.P_COL_ID + bit / 8] ^= (byte)(1 << bit % 8);

                Issue2953_Versions_Tests.RebuildAll(bytes, log, out var rows, damage: x => Buffer.BlockCopy(old.Array, old.Offset, x, page.Offset, PAGE_SIZE));

                rows.Should().HaveCount(2);
            }
        }

        [Fact]
        public void The_documents_of_a_page_never_move_to_an_empty_collection()
        {
            byte[] Create(char letter) => Issue2953_Reports_Tests.Legacy(db =>
            {
                db.GetCollection("a").Insert(Enumerable.Range(1, 5).Select(x => Issue2953_Versions_Tests.Document(x, letter, 600)));
                db.GetCollection("b").Insert(Issue2953_Versions_Tests.Document(1, 'b', 600));
                db.GetCollection("b").DeleteAll();
            }, Collation.Default);
            // The last commit changed every document of the page
            var bytes = Create('z');
            var page = Issue2953_Reports_Tests.DataPages(bytes).Single();
            var log = Issue2953_Versions_Tests.Commit(page.ToArray());
            new BufferSlice(log, 0, PAGE_SIZE).Write(new HeaderPage(new PageBuffer(bytes.Take(PAGE_SIZE).ToArray(), 0, 0)).GetCollectionPageID("b"), BasePage.P_COL_ID);
            var old = Issue2953_Reports_Tests.DataPages(Create('a')).Single();
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            Buffer.BlockCopy(old.Array, old.Offset, bytes, page.Offset, PAGE_SIZE);
            bytes[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            File.WriteAllBytes(file.Filename, bytes);
            File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), log);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);

            db.GetCollection("a").Count().Should().Be(5);
            db.GetCollection("b").Count().Should().Be(0);
            db.GetCollection("_rebuild_errors").FindAll().Count(x => x["message"].AsString.Contains(" is not kept")).Should().Be(5);
        }

        [Theory]
        [InlineData(1, false, false)]
        [InlineData(1, true, false)]
        [InlineData(3, false, false)]
        [InlineData(3, true, false)]
        [InlineData(3, true, true)]
        [InlineData(12, false, true)]
        public void A_page_moves_back_when_the_other_collection_has_some_of_its_ids(int count, bool updated, bool later)
        {
            byte[] Create(bool more) => Issue2953_Reports_Tests.Legacy(db =>
            {
                db.GetCollection("a").Insert(Enumerable.Range(1, 5).Select(x => Issue2953_Versions_Tests.Document(x, 'a', 600)));
                db.GetCollection("b").Insert(Enumerable.Range(1, count).Select(x => Issue2953_Versions_Tests.Document(x, 'b', 600)));
                if (!more) return;
                db.GetCollection("a").Insert(Enumerable.Range(6, 5).Select(x => Issue2953_Versions_Tests.Document(x, 'a', 600)));
                if (updated) db.GetCollection("a").Update(Enumerable.Range(1, 10).Select(x => Issue2953_Versions_Tests.Document(x, 'z', 600)));
            }, Collation.Default);

            // The data file has the state after the commit, except for the old version of the page
            var bytes = Create(true);
            var pages = Issue2953_Reports_Tests.DataPages(bytes);
            var log = Issue2953_Versions_Tests.Commit(pages[0].ToArray());
            new BufferSlice(log, 0, PAGE_SIZE).Write(pages.Select(x => x.ReadUInt32(BasePage.P_COL_ID)).First(x => x != pages[0].ReadUInt32(BasePage.P_COL_ID)), BasePage.P_COL_ID);
            // A later commit on the page of the other collection could have deleted documents
            if (later) log = log.Concat(Issue2953_Versions_Tests.Commit(pages[1].ToArray())).ToArray();
            var old = Issue2953_Reports_Tests.DataPages(Create(false))[0];

            Issue2953_Versions_Tests.RebuildAll(bytes, log, out var rows, damage: x => Buffer.BlockCopy(old.Array, old.Offset, x, pages[0].Offset, PAGE_SIZE))
                .Should().Contain(x => x.StartsWith("Data page " + pages[0].ReadUInt32(BasePage.P_PAGE_ID) + " belongs to collection page"));

            rows.Should().HaveCount(10 + count);
        }

        [Fact]
        public void A_page_that_only_the_log_has_moves_to_its_collection_in_spite_of_the_same_ids()
        {
            var bytes = Twins();
            var pages = Issue2953_Reports_Tests.DataPages(bytes);
            var half = pages.Length / 2;

            for (var i = 0; i < pages.Length; i++)
            {
                var log = Issue2953_Versions_Tests.Commit(pages[i].ToArray());
                new BufferSlice(log, 0, PAGE_SIZE).Write(pages[(i + half) % pages.Length].ReadUInt32(BasePage.P_COL_ID), BasePage.P_COL_ID);

                var errors = Issue2953_Versions_Tests.RebuildAll(bytes, log, out var rows, damage: x => Array.Clear(x, pages[i].Offset, PAGE_SIZE));

                rows.Should().HaveCount(80);
                errors.Should().Contain(x => x.StartsWith("Data page " + pages[i].ReadUInt32(BasePage.P_PAGE_ID) + " belongs to collection page"));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Small_documents_stay_in_their_collection_when_its_number_on_the_page_is_damaged(bool exists)
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                db.GetCollection("a").Insert(Enumerable.Range(1, 260).Select(x => new BsonDocument { ["_id"] = x, ["m"] = x }));
                db.GetCollection("b").Insert(Enumerable.Range(1, 900).Select(x => new BsonDocument { ["_id"] = x, ["m"] = -x }));
            }, Collation.Default);
            var pages = Issue2953_Reports_Tests.DataPages(bytes);
            var a = pages.First().ReadUInt32(BasePage.P_COL_ID);

            foreach (var page in pages.Where(x => x.ReadUInt32(BasePage.P_COL_ID) != a))
            {
                var errors = Issue2953_Versions_Tests.RebuildAll(bytes, new byte[0], out var rows, damage: x =>
                    new BufferSlice(x, page.Offset, PAGE_SIZE).Write(exists ? a : 255u, BasePage.P_COL_ID));

                rows.Should().HaveCount(1160);
                errors.Should().ContainSingle(x => x.StartsWith("Data page " + page.ReadUInt32(BasePage.P_PAGE_ID) + " belongs to collection page"));
            }
        }

        [Theory]
        [InlineData(1, ConnectionType.Direct)]
        [InlineData(5, ConnectionType.Direct)]
        [InlineData(1, ConnectionType.Shared)]
        [InlineData(5, ConnectionType.Shared)]
        public void A_block_shorter_than_its_own_header_is_damage(int length, ConnectionType connection)
        {
            var source = new DamagedLegacyFile();
            var address = source.RowAddress(5);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);

            void Damage()
            {
                using var stream = new FileStream(file.Filename, FileMode.Open, FileAccess.Write);
                stream.Position = BasePage.GetPagePosition(address.PageID) + BasePage.CalcLengthAddr(address.Index);
                stream.Write(BitConverter.GetBytes((ushort)length), 0, 2);
            }

            void Read(bool readOnly)
            {
                using var db = Issue2953_Tests.Open(file.Filename, null, connection, readOnly: readOnly);
                Issue2953_Tests.AssertDamage(Record.Exception(() => db.GetCollection(DamagedLegacyFile.Rows).FindAll().Count()));
            }

            // Never converted, and then after the conversion: this page still has no checksum
            source.Save(file.Filename, null);
            Damage();
            Read(true);
            source.Save(file.Filename, null);
            using (var db = Issue2953_Tests.Open(file.Filename, null, connection)) db.GetCollection("new").Insert(new BsonDocument());
            Damage();
            Read(false);

            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, connection, autoRebuild: true);
            rebuilt.GetCollection(DamagedLegacyFile.Rows).Count().Should().Be(DamagedLegacyFile.RowCount - 1);
        }

        /// <summary>Two collections with the same _ids in the same slots.</summary>
        private static byte[] Twins(Action<LiteDatabase> change = null) => Issue2953_Reports_Tests.Legacy(db =>
        {
            foreach (var name in new[] { "a", "b" })
            {
                db.GetCollection(name).Insert(Enumerable.Range(1, 40).Select(x => Issue2953_Versions_Tests.Document(x, name[0], 700)));
            }

            change?.Invoke(db);
        }, Collation.Default);

        /// <summary>The primary key node of a document in collection "a".</summary>
        private static BufferSlice PrimaryNode(byte[] bytes, int id)
        {
            for (var offset = 0; offset < bytes.Length; offset += PAGE_SIZE)
            {
                if (bytes[offset + BasePage.P_PAGE_TYPE] != (byte)PageType.Index) continue;

                var content = new byte[PAGE_SIZE];
                Buffer.BlockCopy(bytes, offset, content, 0, PAGE_SIZE);
                var page = new IndexPage(new PageBuffer(content, 0, 0));

                foreach (var index in page.GetUsedIndexs())
                {
                    var node = page.GetIndexNode(index);

                    if (node.Slot == 0 && node.Key == id)
                    {
                        var slice = new BufferSlice(bytes, offset, PAGE_SIZE);
                        return slice.Slice(slice.ReadUInt16(BasePage.CalcPositionAddr(index)), slice.ReadUInt16(BasePage.CalcLengthAddr(index)));
                    }
                }
            }

            throw new InvalidOperationException("No node for " + id);
        }
    }
}
