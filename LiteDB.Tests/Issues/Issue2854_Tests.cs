using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Page lists and block chains of a damaged file can be circular or lead to other pages. Every walk must end, report
    /// the damage with the error that starts AutoRebuild, and touch nothing that belongs to another collection.
    /// </summary>
    public class Issue2854_Tests
    {
        private const string Rows = DamagedLegacyFile.Rows;
        private const string Others = DamagedLegacyFile.Others;
        private const int BigRow = 10; // has a second data block

        [Theory]
        [InlineData(1, null, ConnectionType.Direct)]
        [InlineData(2, null, ConnectionType.Direct)]
        [InlineData(5, null, ConnectionType.Direct)]
        [InlineData(5, "secret", ConnectionType.Direct)]
        [InlineData(5, null, ConnectionType.Shared)]
        public void Dropping_a_collection_with_a_circular_data_page_list_reports_damage(int length, string password, ConnectionType connection)
        {
            var source = new DamagedLegacyFile();
            var pages = source.Pages(Rows, PageType.Data).Take(length).ToArray();
            for (var i = 0; i < length; i++) source.Page(pages[i]).Write(pages[(i + 1) % length], BasePage.P_NEXT_PAGE_ID);
            FreeDataPages(source, Rows, pages[0]);

            VerifyRefusedAndRebuilt(source, password, connection, db => db.DropCollection(Rows));
        }

        [Fact]
        public void Dropping_a_collection_never_reclaims_the_pages_of_another()
        {
            var source = new DamagedLegacyFile();
            FreeDataPages(source, Rows, source.Pages(Others, PageType.Data).First());

            VerifyRefusedAndRebuilt(source, null, ConnectionType.Direct, db => db.DropCollection(Rows));
        }

        [Fact]
        public void Dropping_a_collection_stops_at_a_page_of_another_type()
        {
            var source = new DamagedLegacyFile();
            FreeDataPages(source, Rows, source.Pages(Rows, PageType.Index).First());

            VerifyRefusedAndRebuilt(source, null, ConnectionType.Direct, db => db.DropCollection(Rows));
        }

        [Theory]
        [InlineData(null, ConnectionType.Direct)]
        [InlineData("secret", ConnectionType.Direct)]
        [InlineData(null, ConnectionType.Shared)]
        public void Changing_a_document_with_a_circular_block_chain_reports_damage(string password, ConnectionType connection)
        {
            foreach (var change in new Action<LiteDatabase>[]
            {
                db => db.GetCollection(Rows).Delete(BigRow),
                db => db.GetCollection(Rows).Update(new BsonDocument { ["_id"] = BigRow, ["name"] = "short" }),
                db => db.GetCollection(Rows).Update(DamagedLegacyFile.Row(BigRow).With("payload", new string('x', 50_000)))
            })
            {
                var source = new DamagedLegacyFile();
                var blocks = source.Blocks(source.RowAddress(BigRow)).ToArray();
                blocks.Length.Should().BeGreaterThan(1);
                source.Segment(blocks.Last()).Write(blocks.Last(), DataBlock.P_NEXT_BLOCK);

                // The document ends before the damaged link, so the rebuild keeps it
                VerifyRefusedAndRebuilt(source, password, connection, change);
            }
        }

        [Fact]
        public void Changing_a_document_never_frees_a_block_of_another_one()
        {
            foreach (var target in new Func<DamagedLegacyFile, PageAddress>[]
            {
                x => x.RowAddress(BigRow + 1),
                x => x.Nodes(Others, "_id").First().DataBlock
            })
            {
                var source = new DamagedLegacyFile();
                source.Segment(source.Blocks(source.RowAddress(BigRow)).Last()).Write(target(source), DataBlock.P_NEXT_BLOCK);

                VerifyRefusedAndRebuilt(source, null, ConnectionType.Direct, db => db.GetCollection(Rows).Delete(BigRow), readable: false);
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        public void A_circular_list_of_empty_pages_gives_every_page_once(int length)
        {
            var source = new DamagedLegacyFile();
            var free = source.Header.ReadUInt32(HeaderPage.P_FREE_EMPTY_PAGE_ID);
            var last = free;
            for (var i = 1; i < length; i++) last = source.Page(last).ReadUInt32(BasePage.P_NEXT_PAGE_ID);
            source.Page(last).Write(free, BasePage.P_NEXT_PAGE_ID);

            VerifyAccepted(source);
        }

        [Theory]
        [InlineData(BasePage.P_PAGE_ID)]
        [InlineData(BasePage.P_PAGE_FORMAT)]
        [InlineData(BasePage.P_PAGE_TYPE)]
        public void A_damaged_empty_page_is_never_used_and_costs_no_document(int position)
        {
            var source = new DamagedLegacyFile();
            var second = source.Page(source.Header.ReadUInt32(HeaderPage.P_FREE_EMPTY_PAGE_ID)).ReadUInt32(BasePage.P_NEXT_PAGE_ID);
            source.Page(second)[position] = 3;

            VerifyAccepted(source);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_circular_list_of_pages_with_free_space_never_loses_a_document(bool indexPages)
        {
            var source = new DamagedLegacyFile();
            var pages = source.Pages(Rows, indexPages ? PageType.Index : PageType.Data).Take(3).ToArray();
            for (var i = 0; i < pages.Length; i++) source.Page(pages[i]).Write(pages[(i + 1) % pages.Length], BasePage.P_NEXT_PAGE_ID);
            if (!indexPages)
            {
                FreeDataPages(source, Rows, pages[0]);
            }
            else
            {
                var buffer = source.Buffer(source.CollectionPageID(Rows));
                var collection = new CollectionPage(buffer);
                foreach (var index in collection.GetCollectionIndexes()) index.FreeIndexPageList = pages[0];
                collection.UpdateBuffer();
                System.Buffer.BlockCopy(buffer.Array, buffer.Offset, source.Bytes, (int)collection.PageID * PAGE_SIZE, PAGE_SIZE);
            }

            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            source.Save(file.Filename, null);
            var error = Bounded(() =>
            {
                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                for (var i = 100; i < 200; i++) db.GetCollection(Rows).Insert(DamagedLegacyFile.Row(i));
                for (var i = 100; i < 200; i++) db.GetCollection(Rows).Delete(i);
            });
            if (error != null) Issue2953_Tests.AssertDamage(error);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true)) AssertOriginalDocuments(db);
        }

        /// <summary>The damage is harmless: every write works and every document is there.</summary>
        private static void VerifyAccepted(DamagedLegacyFile source)
        {
            using var file = new TempFile();
            source.Save(file.Filename, null);
            Bounded(() =>
            {
                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                // In one transaction and in several: a page is free again only after the commit
                db.GetCollection("bulk").Insert(Enumerable.Range(1, 40).Select(Large));
                for (var i = 1; i <= 10; i++) db.GetCollection("single").Insert(Large(i));
            }).Should().BeNull();

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct))
            {
                AssertOriginalDocuments(db);
                db.GetCollection("bulk").FindAll().Select(x => x.ToString()).Should().Equal(Enumerable.Range(1, 40).Select(x => Large(x).ToString()));
                db.GetCollection("single").FindAll().Select(x => x.ToString()).Should().Equal(Enumerable.Range(1, 10).Select(x => Large(x).ToString()));
            }
        }

        private static BsonDocument Large(int id) => new BsonDocument { ["_id"] = id, ["p"] = new string('l', 3000) };

        private static void FreeDataPages(DamagedLegacyFile file, string collection, uint first) =>
            file.Page(file.CollectionPageID(collection)).Write(first, PAGE_HEADER_SIZE);

        private static void VerifyRefusedAndRebuilt(DamagedLegacyFile source, string password, ConnectionType connection, Action<LiteDatabase> change, bool readable = true)
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            source.Save(file.Filename, password);

            for (var i = 0; i < 2; i++)
            {
                Issue2953_Tests.AssertDamage(Bounded(() =>
                {
                    using var db = Issue2953_Tests.Open(file.Filename, password, connection);
                    change(db);
                }));

                // The failed change was rolled back
                if (!readable) continue;
                using var unchanged = Issue2953_Tests.Open(file.Filename, password, connection, readOnly: true);
                AssertOriginalDocuments(unchanged);
            }

            using (var db = Issue2953_Tests.Open(file.Filename, password, connection, autoRebuild: true))
            {
                AssertOriginalDocuments(db);
                File.Exists(backup.Name).Should().BeTrue("a shared connection opens the file with its first operation");
                Bounded(() => change(db)).Should().BeNull("the rebuild repaired the lists");
            }
        }

        private static void AssertOriginalDocuments(LiteDatabase db)
        {
            db.GetCollection(Rows).Find("_id < 100").OrderBy(x => x["_id"].AsInt32).Select(x => x.ToString())
                .Should().Equal(Enumerable.Range(1, DamagedLegacyFile.RowCount).Select(x => DamagedLegacyFile.Row(x).ToString()));
            db.GetCollection(Others).FindAll().OrderBy(x => x["value"].AsInt32).Select(x => x.ToString())
                .Should().Equal(Enumerable.Range(1, DamagedLegacyFile.OtherCount).Select(x => DamagedLegacyFile.Other(x).ToString()));
        }

        private static Exception Bounded(Action action)
        {
            var task = Task.Run(() => Record.Exception(action));
            task.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue("a walk over damaged pages must end");
            return task.Result;
        }
    }

    internal static class Issue2854_Extensions
    {
        internal static BsonDocument With(this BsonDocument document, string name, BsonValue value)
        {
            document[name] = value;
            return document;
        }
    }
}
