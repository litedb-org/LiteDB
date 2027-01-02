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

        /// <summary>
        /// The new text ends with one of the blocks, and the damaged link of that block leads back into the document.
        /// </summary>
        [Theory]
        [InlineData(2, 2, 1)]
        [InlineData(3, 1, 1)]
        [InlineData(3, 2, 1)]
        [InlineData(3, 3, 1)]
        [InlineData(3, 3, 2)]
        [InlineData(4, 2, 1)]
        [InlineData(4, 3, 2)]
        public void Updating_a_document_never_frees_a_block_that_it_just_wrote(int blocks, int newBlocks, int target)
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            var source = new DamagedLegacyFile();
            var full = DataService.MAX_DATA_BYTES_PER_PAGE;
            source.Save(file.Filename, null);
            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct)) db.GetCollection("chain").Insert(Sized(blocks * full, 'a'));

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct))
            {
                var error = Bounded(() => db.GetCollection("chain").Update(Sized(newBlocks * full, 'b')));
                error.Should().BeNull("the healthy chain can shrink to any length");
                db.GetCollection("chain").Update(Sized(blocks * full, 'a')).Should().BeTrue();
            }

            DamageStoredChain(file.Filename, blocks, target);

            Issue2953_Tests.AssertDamage(Bounded(() =>
            {
                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                db.GetCollection("chain").Update(Sized(newBlocks * full, 'b'));
            }));

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true))
            {
                db.GetCollection("chain").FindById(1).ToString().Should().Be(Sized(blocks * full, 'a').ToString());
                AssertOriginalDocuments(db);
            }
        }

        /// <summary>A document of exactly this many bytes.</summary>
        private static BsonDocument Sized(int length, char text)
        {
            var document = new BsonDocument { ["_id"] = 1, ["p"] = "" };
            document["p"] = new string(text, length - document.GetBytesCount(true));
            document.GetBytesCount(true).Should().Be(length);
            return document;
        }

        /// <summary>Let the last block of the only document in "chain" lead to the block with this number.</summary>
        private static void DamageStoredChain(string filename, int blocks, int target)
        {
            var bytes = File.ReadAllBytes(filename);
            var header = new HeaderPage(new PageBuffer(bytes.Take(PAGE_SIZE).ToArray(), 0, 0));
            var colID = header.GetCollectionPageID("chain");
            var pages = Enumerable.Range(1, bytes.Length / PAGE_SIZE - 1).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE))
                .Where(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Data && x.ReadUInt32(BasePage.P_COL_ID) == colID && x[BasePage.P_ITEMS_COUNT] != 0).ToArray();
            pages.Length.Should().Be(blocks);
            BufferSlice Block(BufferSlice page) => page.Slice(page.ReadUInt16(BasePage.CalcPositionAddr(0)), page.ReadUInt16(BasePage.CalcLengthAddr(0)));

            var chain = new System.Collections.Generic.List<BufferSlice> { pages.Single(x => !Block(x).ReadBool(DataBlock.P_EXTEND)) };
            while (chain.Count < blocks)
            {
                var next = Block(chain.Last()).ReadPageAddress(DataBlock.P_NEXT_BLOCK);
                chain.Add(pages.Single(x => x.ReadUInt32(BasePage.P_PAGE_ID) == next.PageID));
            }

            var last = chain.Last();
            Block(last).Write(new PageAddress(chain[target].ReadUInt32(BasePage.P_PAGE_ID), 0), DataBlock.P_NEXT_BLOCK);
            if (last[BasePage.P_PAGE_FORMAT] != PageChecksum.Legacy) PageChecksum.Write(last);
            File.WriteAllBytes(filename, bytes);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_segment_that_reaches_into_its_neighbour_never_clears_it(bool delete)
        {
            var source = new DamagedLegacyFile();
            var address = source.RowAddress(3);
            var page = source.Page(address.PageID);
            var length = page.ReadUInt16(BasePage.CalcLengthAddr(address.Index));
            page.Write((ushort)(length + 200), BasePage.CalcLengthAddr(address.Index));

            VerifyRefusedAndRebuilt(source, null, ConnectionType.Direct, db =>
            {
                if (delete) db.GetCollection(Rows).Delete(3);
                else db.GetCollection(Rows).Update(new BsonDocument { ["_id"] = 3, ["name"] = "short" });
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_page_with_an_unknown_free_list_reports_damage(bool indexPages)
        {
            var type = indexPages ? PageType.Index : PageType.Data;
            var source = new DamagedLegacyFile();
            foreach (var page in source.Pages(Rows, type)) source.Page(page)[BasePage.P_INITIAL_SLOT] = 77;

            VerifyRefusedAndRebuilt(source, null, ConnectionType.Direct, db => db.GetCollection(Rows).Delete(3));
        }

        [Fact]
        public void Empty_pages_that_kept_their_old_content_are_reused()
        {
            var source = new DamagedLegacyFile();
            for (var next = source.Header.ReadUInt32(HeaderPage.P_FREE_EMPTY_PAGE_ID); next != uint.MaxValue; next = source.Page(next).ReadUInt32(BasePage.P_NEXT_PAGE_ID))
            {
                for (var i = PAGE_HEADER_SIZE; i < PAGE_SIZE; i++) source.Page(next)[i] = 0x55;
            }

            VerifyAccepted(source);
        }

        [Fact]
        public void The_free_list_never_gives_a_page_that_the_same_transaction_emptied()
        {
            var source = new DamagedLegacyFile();
            source.Header.Write(source.RowAddress(3).PageID, HeaderPage.P_FREE_EMPTY_PAGE_ID);
            using var file = new TempFile();
            source.Save(file.Filename, null);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct))
            {
                Bounded(() =>
                {
                    db.BeginTrans();
                    db.GetCollection(Rows).DeleteMany("_id > 0").Should().Be(DamagedLegacyFile.RowCount);
                    db.GetCollection(Rows).Insert(Enumerable.Range(1, DamagedLegacyFile.RowCount).Select(DamagedLegacyFile.Row));
                    db.Commit();
                }).Should().BeNull();
            }

            VerifyDocuments(file.Filename);
        }

        [Fact]
        public void Listing_a_circular_page_list_reports_damage()
        {
            var source = new DamagedLegacyFile();
            var page = source.Pages(Rows, PageType.Data).First();
            source.Page(page).Write(page, BasePage.P_NEXT_PAGE_ID);

            VerifyRefusedAndRebuilt(source, null, ConnectionType.Direct, db => db.Execute($"SELECT $ FROM $page_list({page})").ToArray());
        }

        [Theory]
        [InlineData(5, 0)] // no levels
        [InlineData(5, 9)] // more levels than a node has
        [InlineData(6, 200)] // more neighbours than a level has
        [InlineData(170, 255)] // vector past the node
        public void A_damaged_vector_node_is_reported(int position, byte value)
        {
            var buffer = new PageBuffer(new byte[PAGE_SIZE], 0, 0) { ShareCounter = BUFFER_WRITABLE };
            var page = new VectorIndexPage(buffer, 1) { ColID = 2 };
            var length = VectorIndexNode.GetLength(3, out _);
            page.InsertNode(new PageAddress(9, 0), new float[] { 1, 2, 3 }, length, 1, PageAddress.Empty);
            page.GetNode(0).ReadVector().Should().Equal(1, 2, 3);
            page.GetNode(0).GetNeighbors(0).Should().BeEmpty();

            buffer[PAGE_HEADER_SIZE + position] = value;

            var error = Record.Exception(() => page.GetNode(0).GetNeighbors(0));
            buffer.ShareCounter = 0; // a buffer must not be collected while it is in use
            Issue2953_Tests.AssertDamage(error);
        }

        private static void VerifyDocuments(string filename)
        {
            using var db = Issue2953_Tests.Open(filename, null, ConnectionType.Direct);
            AssertOriginalDocuments(db);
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
