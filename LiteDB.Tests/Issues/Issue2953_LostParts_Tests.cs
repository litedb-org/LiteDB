using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>Two damages at a time: what a rebuild cannot find any more must at least be in its report.</summary>
    public class Issue2953_LostParts_Tests
    {
        private const string Rows = DamagedLegacyFile.Rows;
        private const string Others = DamagedLegacyFile.Others;

        [Theory]
        [InlineData("key type")]
        [InlineData("slot")]
        [InlineData("levels")]
        public void A_document_hidden_by_its_block_and_its_key_is_reported(string node)
        {
            Verify(source =>
            {
                source.RowBytes(23)[DataBlock.P_EXTEND] = 1;
                var bytes = source.NodeBytes("_id", 23);
                if (node == "key type") bytes[DamagedLegacyFile.KeyPosition(bytes)] = 0x3F;
                else bytes[node == "slot" ? 0 : 1] = 77;
            }, db =>
            {
                Ids(db, Rows).Should().HaveCount(DamagedLegacyFile.RowCount - 1);
                Errors(db).Should().Contain(x => x.Contains("belongs to no document"));
            });
        }

        [Theory]
        [InlineData(BasePage.P_PAGE_TYPE, 0)]
        [InlineData(BasePage.P_PAGE_TYPE, 1)]
        [InlineData(BasePage.P_PAGE_TYPE, 99)]
        [InlineData(BasePage.P_ITEMS_COUNT, 0)]
        [InlineData(BasePage.P_HIGHEST_INDEX, 0)]
        [InlineData(BasePage.P_HIGHEST_INDEX, 255)]
        public void Pages_that_hide_their_content_are_reported(int position, byte value)
        {
            var damaged = new List<uint>();

            Verify(source =>
            {
                damaged.Add(source.RowAddress(23).PageID);
                damaged.AddRange(source.Pages(Rows, PageType.Index));
                foreach (var pageID in damaged) source.Page(pageID)[position] = value;
            }, db =>
            {
                var reports = Errors(db);
                foreach (var pageID in damaged) reports.Should().Contain(x => x.StartsWith($"Page {pageID} "));
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_collection_without_name_and_data_page_type_is_found_by_its_primary_key(bool otherPage)
        {
            var othersID = 0u;

            Verify(source =>
            {
                othersID = source.CollectionPageID(Others);
                foreach (var pageID in source.Pages(Others, PageType.Data)) source.Page(pageID)[BasePage.P_PAGE_TYPE] = 0;
                if (otherPage) source.Header.Write(9_999_999u, HeaderPage.P_COLLECTIONS + DamagedLegacyFile.Find(source.Header.Slice(HeaderPage.P_COLLECTIONS, HeaderPage.COLLECTIONS_SIZE), Others) + Others.Length + 1);
                else source.Header.Write(-1, HeaderPage.P_COLLECTIONS);
            }, db => Ids(db, "col_" + othersID).Should().HaveCount(DamagedLegacyFile.OtherCount));
        }

        [Theory]
        [InlineData("other-3")]
        [InlineData("Other-3")]
        public void A_damaged_id_that_the_collation_finds_equal_to_another_does_not_stop_the_rebuild(string damaged)
        {
            Verify(source =>
            {
                var bytes = source.Segment(source.Node(Others, "_id", "other-2").DataBlock);
                var at = DamagedLegacyFile.Find(bytes, "other-2");
                for (var i = 0; i < damaged.Length; i++) bytes[at + i] = (byte)damaged[i];
            }, db =>
            {
                Ids(db, Others).Select(x => x.AsString).Should().BeEquivalentTo("other-1", "other-3", "other-4", "other-5");
                db.GetCollection(Others).FindById("other-3")["value"].AsInt32.Should().Be(3);
                Errors(db).Should().Contain(x => x.StartsWith("Document other-2 at ") || x.StartsWith("Document \"other-2\" at "));
            });
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        public void Indexes_that_the_collection_page_does_not_count_are_reported(byte count)
        {
            Verify(source => source.Page(source.CollectionPageID(Rows))[96] = count, db =>
            {
                Ids(db, Rows).Should().HaveCount(DamagedLegacyFile.RowCount);
                Errors(db).Count(x => x.Contains("no such index")).Should().Be(5 - Math.Max((int)count, 1));
            });
        }

        [Fact]
        public void Two_indexes_with_one_name_are_reported()
        {
            Verify(source =>
            {
                var page = source.Page(source.CollectionPageID(Rows));
                var at = DamagedLegacyFile.Find(page, "tags");
                for (var i = 0; i < 4; i++) page[at + i] = (byte)"name"[i];
            }, db => Errors(db).Should().Contain(x => x.Contains("no such index")));
        }

        [Fact]
        public void Many_collections_without_names_fit_into_the_new_file()
        {
            const int count = 650;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            SaveCollections(file.Filename, Enumerable.Range(0, count).Select(x => "c" + x), header => header.Write(-1, HeaderPage.P_COLLECTIONS));

            using var db = Rebuild(file.Filename);
            var names = db.GetCollectionNames().Where(x => x != "_rebuild_errors").ToArray();
            names.Should().HaveCount(count);
            names.Select(x => db.GetCollection(x).FindAll().Single()["name"].AsString).Should().BeEquivalentTo(Enumerable.Range(0, count).Select(x => "c" + x));
            Errors(db).Count(x => x.Contains("is lost, its documents are in")).Should().Be(count);
        }

        [Fact]
        public void A_report_without_space_does_not_cost_the_documents()
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            var names = new List<string>();
            for (int i = 0, size = 5; size + 6 + ("c" + i).Length <= HeaderPage.COLLECTIONS_SIZE - 12; i++)
            {
                names.Add("c" + i);
                size += 6 + names[i].Length;
            }
            SaveCollections(file.Filename, names, MarkWithWrongPageCount);

            using var db = Rebuild(file.Filename);
            db.GetCollectionNames().Should().BeEquivalentTo(names);
            db.GetCollection(names.Last()).Count().Should().Be(1);
        }

        [Fact]
        public void A_report_goes_beside_documents_with_other_ids()
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            SaveCollections(file.Filename, new[] { "_rebuild_errors" }, MarkWithWrongPageCount);

            using var db = Rebuild(file.Filename);
            db.GetCollection("_rebuild_errors").FindById("id")["name"].AsString.Should().Be("_rebuild_errors");
            db.GetCollection("_rebuild_errors").Count("$.message LIKE '%LastPageID%'").Should().Be(1);
        }

        [Fact]
        public void A_unique_index_that_recovered_documents_contradict_is_reported_and_left_out()
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                var col = db.GetCollection("a");
                col.EnsureIndex("first", "$.u", true);
                col.EnsureIndex("second", "$.u + 1", true);
                col.EnsureIndex("other", "$.o", true);
                col.Insert(Enumerable.Range(1, 40).Select(x => new BsonDocument { ["_id"] = x, ["u"] = 1000000 + x, ["o"] = x }));
            }, Collation.Default);
            var page = Issue2953_Reports_Tests.DataPages(bytes).First();
            var at = Enumerable.Range(0, PAGE_SIZE - 4).Single(x => page.ReadInt32(x) == 1000002);
            page.Write(1000001, at);
            new BufferSlice(bytes, 0, PAGE_SIZE)[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            // A rebuild that the caller asked for fails and changes nothing
            Record.Exception(() => Issue2953_Reports_Tests.Rebuild(file.Filename)).Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            File.ReadAllBytes(file.Filename).Should().Equal(bytes);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            db.GetCollection("a").Count().Should().Be(40);
            db.GetCollection("$indexes").FindAll().Where(x => x["collection"] == "a").Select(x => x["name"].AsString).Should().BeEquivalentTo("_id", "other");
            db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).Should().HaveCount(2)
                .And.Contain(x => x.Contains("'first'")).And.Contain(x => x.Contains("'second'"));
        }

        /// <summary>The rebuild reports the page count and loses nothing.</summary>
        private static void MarkWithWrongPageCount(BufferSlice header)
        {
            header.Write(9999u, HeaderPage.P_LAST_PAGE_ID);
            header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
        }

        /// <summary>A file of 5.x with one document in each collection.</summary>
        private static void SaveCollections(string filename, IEnumerable<string> names, Action<BufferSlice> damage)
        {
            using var data = new MemoryStream();
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = new MemoryStream(), CompactStorage = CompactStorageMode.Legacy })))
            {
                db.BeginTrans();
                foreach (var name in names) db.GetCollection(name).Insert(new BsonDocument { ["_id"] = "id", ["name"] = name });
                db.Commit();
                db.Checkpoint();
            }
            using var copy = ChecksumTestFiles.Copy(data.ToArray());
            ChecksumTestFiles.MakeLegacy(copy, new MemoryStream(), null);
            var bytes = copy.ToArray();
            damage(new BufferSlice(bytes, 0, PAGE_SIZE));
            File.WriteAllBytes(filename, bytes);
        }

        private static void Verify(Action<DamagedLegacyFile> damage, Action<LiteDatabase> verify)
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            var source = new DamagedLegacyFile();
            damage(source);
            source.Header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            source.Save(file.Filename, null);

            using var db = Rebuild(file.Filename);
            verify(db);
        }

        private static LiteDatabase Rebuild(string filename) => Issue2953_Tests.Open(filename, null, ConnectionType.Direct, autoRebuild: true);

        private static BsonValue[] Ids(LiteDatabase db, string collection) => db.GetCollection(collection).FindAll().Select(x => x["_id"]).ToArray();

        private static string[] Errors(LiteDatabase db) => db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).ToArray();
    }
}
