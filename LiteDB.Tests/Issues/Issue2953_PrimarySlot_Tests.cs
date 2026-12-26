using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using LiteDB.Tests.Engine;
using LiteDB.Vector;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// The 5.x releases count the slots of a collection up. After 255 the next index gets slot 0, which the primary key has.
    /// </summary>
    public class Issue2953_PrimarySlot_Tests
    {
        private const string Rows = DamagedLegacyFile.Rows;

        [Theory]
        [InlineData("name")]
        [InlineData("group")]
        [InlineData("upper")]
        [InlineData("tags")]
        public void An_index_in_the_slot_of_the_primary_key_gets_its_own(string index)
        {
            var source = new DamagedLegacyFile();
            MoveToPrimarySlot(source, index);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            source.Save(file.Filename, null);

            var options = new RebuildOptions();
            new RebuildService(new EngineSettings { Filename = file.Filename }).Rebuild(options, Collation.Default);
            options.Errors.Select(x => x.Message).Should().BeEmpty("the file is healthy");
            File.Delete(backup.Name);
            source.Save(file.Filename, null);

            for (var open = 0; open < 2; open++)
            {
                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
                var rows = db.GetCollection(Rows);
                rows.FindAll().OrderBy(x => x["_id"].AsInt32).Select(x => x.ToString())
                    .Should().Equal(Enumerable.Range(1, DamagedLegacyFile.RowCount).Select(x => DamagedLegacyFile.Row(x).ToString()));
                var row = DamagedLegacyFile.Row(10);
                rows.Delete(10).Should().BeTrue();
                Issue2953_OldFiles_Tests.Found(rows, row).Should().Equal(0, 0, 0);
                rows.Insert(row);
                Issue2953_OldFiles_Tests.Found(rows, row).Should().Equal(1, 1, 1);
                rows.Count("UPPER($.name) >= 'NAME-'").Should().Be(DamagedLegacyFile.RowCount);
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            }

            File.Exists(backup.Name).Should().BeFalse("a healthy file needs no rebuild");
            var pages = DamagedLegacyFile.ReadPages(file.Filename, null);
            foreach (var bytes in Enumerable.Range(0, pages.Length / PAGE_SIZE).Select(x => pages.Skip(x * PAGE_SIZE).Take(PAGE_SIZE).ToArray()).Where(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Collection))
            {
                new CollectionPage(new PageBuffer(bytes, 0, 0)).GetCollectionIndexes().Select(x => x.Slot).Should().OnlyHaveUniqueItems();
            }
        }

        [Fact]
        public void A_collection_uses_free_slots_after_the_last_one()
        {
            var page = new CollectionPage(new PageBuffer(new byte[PAGE_SIZE], 0, 0), 1);
            page.InsertCollectionIndex("_id", "$._id", true);

            for (var i = 1; i <= 600; i++)
            {
                page.InsertCollectionIndex("i" + i, "$.i", false).Slot.Should().NotBe(0);
                if (i > 2) page.DeleteCollectionIndex("i" + (i - 2));
                page.GetCollectionIndexes().Select(x => x.Slot).Should().OnlyHaveUniqueItems();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_list_of_indexes_can_fill_its_page(bool vector)
        {
            var page = new CollectionPage(new PageBuffer(new byte[PAGE_SIZE], 0, 0), 1);
            page.InsertCollectionIndex("_id", "$._id", true);
            // The page has 8096 bytes for the number of indexes, the indexes and the number of vector indexes
            var rest = CollectionPage.P_INDEXES_COUNT - 2 - CollectionIndex.GetLength("_id", "$._id") - CollectionIndex.GetLength("i", "");
            if (vector) rest -= "i".Length + 1 + VectorIndexMetadata.GetLength();
            Action<string> insert = expression =>
            {
                if (vector) page.InsertVectorIndex("i", expression, 4, VectorDistanceMetric.Cosine);
                else page.InsertCollectionIndex("i", expression, false);
            };
            var expected = "$." + new string('x', rest - 2);

            insert.Invoking(x => x(expected + "x")).Should().Throw<LiteException>();
            insert(expected);

            var read = new CollectionPage(page.UpdateBuffer());
            read.GetCollectionIndex("i").Expression.Should().Be(expected);
            read.GetVectorIndexes().Should().HaveCount(vector ? 1 : 0);
        }

        [Theory]
        [InlineData("name")]
        [InlineData("group")]
        public void The_other_index_does_not_make_the_documents_look_changed(string index)
        {
            var source = new DamagedLegacyFile();
            MoveToPrimarySlot(source, index);
            // Enough to build that index again, but not to write the keys of all documents twice
            source.Header.Write(source.Bytes.Length + 2L * PAGE_SIZE, EnginePragmas.P_LIMIT_SIZE);
            using var file = new TempFile();
            source.Save(file.Filename, null);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);

            db.GetCollection(Rows).Count().Should().Be(DamagedLegacyFile.RowCount);
        }

        [Theory]
        [InlineData(330)]
        [InlineData(450)]
        [InlineData(900)]
        public void Each_index_gets_its_own_free_pages_back(int deleted)
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                var rows = db.GetCollection("a");
                rows.EnsureIndex("tags", "$.t[*]");
                rows.Insert(Enumerable.Range(1, 1000).Select(x => new BsonDocument { ["_id"] = x }));
                rows.DeleteMany("$._id >= 250 AND $._id < 310");
            }, Collation.Default);
            var pages = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE)).ToArray();
            var page = pages.Single(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Collection);
            var primary = DamagedLegacyFile.Find(page, "\0_id\0$._id\0") + 11;
            var tags = DamagedLegacyFile.Find(page, "\0tags\0");
            // The slot of a node names the list of its page: the releases put the pages of the primary key into the other list
            page[tags - 1] = 0;
            tags = DamagedLegacyFile.Find(page, "]\0") + 2;
            foreach (var end in new[] { page.ReadPageAddress(tags + 1), page.ReadPageAddress(tags + 6) }) pages[end.PageID][pages[end.PageID].ReadUInt16(BasePage.CalcPositionAddr(end.Index))] = 0;
            var last = page.ReadUInt32(primary + 12);
            var moved = 1;
            for (; pages[last].ReadUInt32(BasePage.P_NEXT_PAGE_ID) != uint.MaxValue; moved++) last = pages[last].ReadUInt32(BasePage.P_NEXT_PAGE_ID);
            moved.Should().BeGreaterThan(1);
            pages[last].Write(page.ReadUInt32(tags + 12), BasePage.P_NEXT_PAGE_ID);
            pages[page.ReadUInt32(tags + 12)].Write(last, BasePage.P_PREV_PAGE_ID);
            page.Write(page.ReadUInt32(primary + 12), tags + 12);
            page.Write(uint.MaxValue, primary + 12);
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, bytes);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct))
            {
                var rows = db.GetCollection("a");
                rows.Count().Should().Be(940);
                rows.DeleteMany($"$._id <= {deleted}");
                rows.Insert(new BsonDocument { ["_id"] = 5000, ["t"] = new BsonArray(1, 2) });
                rows.Insert(Enumerable.Range(6000, 500).Select(x => new BsonDocument { ["_id"] = x }));
                rows.Find("$.t[*] ANY = 2").Single()["_id"].AsInt32.Should().Be(5000);
                rows.DropIndex("tags").Should().BeTrue();
                rows.Count().Should().Be(1501 - deleted);
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
        }

        [Fact]
        public void A_rebuild_does_not_take_the_keys_of_the_other_index_for_primary_keys()
        {
            BsonValue ID(int id) => new string('k', 900) + id;
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                db.GetCollection("a").EnsureIndex("name", "$.name");
                // The long keys need many pages, which follow the one of the names
                db.GetCollection("a").Insert(Enumerable.Range(10, 40).Select(x => new BsonDocument { ["_id"] = ID(x), ["name"] = "name-" + x }));
            }, Collation.Default);
            MoveToPrimarySlot(bytes);
            foreach (var page in Issue2953_Reports_Tests.DataPages(bytes))
            {
                // Only the primary key leads to the documents now
                for (var i = 0; i <= page[BasePage.P_HIGHEST_INDEX]; i++) page[page.ReadUInt16(BasePage.CalcPositionAddr((byte)i)) + DataBlock.P_EXTEND] = 1;
            }
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            var options = new RebuildOptions();
            new RebuildService(new EngineSettings { Filename = file.Filename }).Rebuild(options, Collation.Default);

            options.Errors.Select(x => x.Message).Should().NotContain(x => x.Contains("is lost"));
            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            rebuilt.GetCollection("a").Count().Should().Be(40);
            rebuilt.GetCollection("a").Find("$.name = 'name-23'").Single()["_id"].Should().Be(ID(23));
        }

        [Theory]
        [InlineData("_id")]
        [InlineData("n")]
        public void The_list_of_a_vector_index_keeps_no_pages_of_another_index(string owner)
        {
            BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["n"] = "name " + id, ["v"] = new BsonVector(new[] { id, 1f }) };

            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                var rows = db.GetCollection("a");
                rows.EnsureIndex("n", "$.n");
                rows.EnsureIndex("v", "$.v", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
                rows.Insert(Enumerable.Range(1, 900).Select(Row));
            }, Collation.Default);
            var pages = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE)).ToArray();
            var page = pages.Single(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Collection);
            if (owner == "n")
            {
                page[DamagedLegacyFile.Find(page, "\0n\0$") - 1] = 0;
                foreach (var nodes in pages.Where(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Index))
                {
                    for (var i = 0; i <= nodes[BasePage.P_HIGHEST_INDEX]; i++)
                    {
                        var node = nodes.ReadUInt16(BasePage.CalcPositionAddr((byte)i));
                        if (nodes[node] == 1) nodes[node] = 0;
                    }
                }
            }
            page[DamagedLegacyFile.Find(page, "\u0001v\0$")] = 1;
            page[DamagedLegacyFile.Find(page, "\u0001v\0$") - 1] = 0;
            page[DamagedLegacyFile.Find(page, "\u0001v\0\u0002\u0002") + 3] = 0;
            // The unique flag, head, tail and the old level byte precede the list
            int List(string expression) => DamagedLegacyFile.Find(page, expression + "\0") + expression.Length + 1 + 1 + 5 + 5 + 1;
            page.Write(page.ReadUInt32(List("$." + owner)), List("$.v"));
            page.Write(uint.MaxValue, List("$." + owner));
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, bytes);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct))
            {
                var rows = db.GetCollection("a");
                db.Execute("SELECT $ FROM $page_list").ToArray().Where(x => x["index"] == "v").Should().BeEmpty();
                rows.Count(Query.StartsWith("n", "name")).Should().Be(900);
                rows.Query().TopKNear("$.v", new[] { 7f, 1f }, 1).ToArray().Single()["_id"].AsInt32.Should().Be(7);
                db.DropCollection("a");
                db.Execute("SELECT $ FROM $dump").ToArray().Select(x => x["pageType"].AsString).Distinct().Should().BeEquivalentTo("Header", "Empty");
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
        }

        [Fact]
        public void A_vector_index_gets_its_own_slot_too()
        {
            BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["v"] = new BsonVector(new[] { id, 1f }) };

            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                db.GetCollection("a").Insert(Enumerable.Range(1, 900).Select(Row));
                db.GetCollection("a").EnsureIndex("v", "$.v", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
            }, Collation.Default);
            var pages = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE));
            var page = pages.Single(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Collection);
            page[DamagedLegacyFile.Find(page, "\u0001\u0001v\0")] = 0;
            page[DamagedLegacyFile.Find(page, "\u0001v\0\u0001\u0002") + 3] = 0;
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, bytes);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct))
            {
                var rows = db.GetCollection("a");
                rows.DeleteMany("$._id > 100").Should().Be(800);
                rows.Insert(Enumerable.Range(2000, 1500).Select(Row));
                rows.DeleteAll().Should().Be(1600);
                rows.Insert(Row(1));
                rows.Count().Should().Be(1);
                rows.Query().TopKNear("$.v", new[] { 1f, 1f }, 1).ToArray().Single()["_id"].AsInt32.Should().Be(1);
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
        }

        [Fact]
        public void Empty_pages_of_the_other_index_are_no_obstacle()
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                db.GetCollection("a").EnsureIndex("name", "$.name");
                db.GetCollection("a").Insert(Enumerable.Range(1, 60).Select(x => new BsonDocument { ["_id"] = x, ["name"] = new string('n', 900) + x }));
            }, Collation.Default);
            MoveToPrimarySlot(bytes);
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, bytes);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);

            db.GetCollection("a").Find(Query.StartsWith("name", "n")).Count().Should().Be(60);
        }

        /// <summary>The index "name" of the only collection.</summary>
        private static void MoveToPrimarySlot(byte[] bytes)
        {
            for (var at = 0; at < bytes.Length; at += PAGE_SIZE)
            {
                var page = new BufferSlice(bytes, at, PAGE_SIZE);
                if (page[BasePage.P_PAGE_TYPE] == (byte)PageType.Collection) page[DamagedLegacyFile.Find(page, "\0name\0") - 1] = 0;
                if (page[BasePage.P_PAGE_TYPE] != (byte)PageType.Index) continue;
                for (var i = 0; i <= page[BasePage.P_HIGHEST_INDEX]; i++) page[page.ReadUInt16(BasePage.CalcPositionAddr((byte)i))] = 0;
            }
        }

        private static void MoveToPrimarySlot(DamagedLegacyFile source, string index)
        {
            var info = source.Collection(Rows).GetCollectionIndex(index);
            foreach (var address in source.Nodes(Rows, index).Select(x => x.Position).Concat(new[] { info.Head, info.Tail }).ToArray()) source.Segment(address)[0] = 0;
            var page = source.Page(source.CollectionPageID(Rows));
            page[DamagedLegacyFile.Find(page, (char)info.Slot + "\0" + index + "\0")] = 0;
        }
    }
}
