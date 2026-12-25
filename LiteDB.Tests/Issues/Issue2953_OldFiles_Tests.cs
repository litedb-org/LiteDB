using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>What releases and crashes leave behind without any damage: it is repaired or skipped, never called damage.</summary>
    public class Issue2953_OldFiles_Tests
    {
        private const string Rows = DamagedLegacyFile.Rows;
        private const string Others = DamagedLegacyFile.Others;
        private const int NextNode = 7;

        [Theory]
        [InlineData("_id", null, ConnectionType.Direct)]
        [InlineData("_id", "secret", ConnectionType.Direct)]
        [InlineData("_id", null, ConnectionType.Shared)]
        [InlineData("name", null, ConnectionType.Direct)]
        [InlineData("group", null, ConnectionType.Direct)]
        [InlineData("tags", null, ConnectionType.Direct)]
        public void Documents_with_a_short_list_of_index_nodes_are_repaired(string index, string password, ConnectionType connection)
        {
            var source = new DamagedLegacyFile();
            // 5.0.6 to 5.0.11 cut the lists; every node is still in its index
            for (var id = 5; id <= DamagedLegacyFile.RowCount; id += 5)
            {
                var address = source.RowAddress(id);
                source.Segment(source.Nodes(Rows, index).First(x => x.DataBlock == address).Position).Write(PageAddress.Empty, NextNode);
            }
            AddStrayBytes(source);
            using var file = new TempFile();
            source.Save(file.Filename, password);

            for (var open = 0; open < 2; open++)
            {
                using var db = Issue2953_Tests.Open(file.Filename, password, connection, autoRebuild: true);
                var rows = db.GetCollection(Rows);
                rows.FindAll().OrderBy(x => x["_id"].AsInt32).Select(x => x.ToString())
                    .Should().Equal(Enumerable.Range(1, DamagedLegacyFile.RowCount).Select(x => DamagedLegacyFile.Row(x).ToString()));
                foreach (var id in new[] { 10, 11 })
                {
                    var row = DamagedLegacyFile.Row(id);
                    // The other nodes of the document would stay in their indexes, also in the unique one
                    rows.Delete(id).Should().BeTrue();
                    Found(rows, row).Should().Equal(0, 0, 0);
                    rows.Insert(row);
                    Found(rows, row).Should().Equal(1, 1, 1);
                }
                rows.Count("$.group >= 0").Should().Be(DamagedLegacyFile.RowCount);
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            }

            File.Exists(Issue2953_Tests.BackupName(file.Filename)).Should().BeFalse("a repair needs no rebuild");
        }

        /// <summary>
        /// The write that cut a list went to a wrong place: into the free space of an index page, or over a link above the
        /// lowest level, which no 5.x release checks.
        /// </summary>
        private static void AddStrayBytes(DamagedLegacyFile source, bool links = true)
        {
            foreach (var pageID in source.Pages(Rows, PageType.Index))
            {
                var page = source.Page(pageID);
                var next = page[BasePage.P_HIGHEST_INDEX] + 1;
                page.Write((ushort)77, BasePage.CalcPositionAddr((byte)next));
                page.Write((ushort)77, BasePage.CalcLengthAddr((byte)(next + 1)));
            }

            if (!links) return;

            var single = source.Nodes(Rows, "name").First(x => x.Levels == 1).Position;
            var tall = source.Nodes(Rows, "name").First(x => x.Levels > 1).Position;
            source.Segment(tall).Write(single, 12 + 2 * PageAddress.SIZE);
        }

        [Fact]
        public void Bytes_in_the_free_space_of_an_index_page_do_not_disturb_a_healthy_collection()
        {
            var source = new DamagedLegacyFile();
            AddStrayBytes(source, links: false);
            using var file = new TempFile();
            source.Save(file.Filename, null);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct))
            {
                var rows = db.GetCollection(Rows);
                foreach (var id in Enumerable.Range(100, 200)) rows.Insert(DamagedLegacyFile.Row(id));
                rows.Count("$.name >= 'name'").Should().Be(DamagedLegacyFile.RowCount + 200);
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
        }

        [Theory]
        [InlineData("text")]
        [InlineData("guid")]
        public void The_reused_indexes_of_a_repaired_collection_find_every_document(string type)
        {
            BsonValue ID(int id) => type == "text" ? "id-" + id : (BsonValue)new Guid(id, 1, 2, new byte[8]);
            BsonDocument Row(int id) => new BsonDocument { ["_id"] = ID(id), ["name"] = "name-" + id };

            using var stream = new MemoryStream();
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, LogStream = new MemoryStream(), CompactStorage = CompactStorageMode.Legacy })))
            {
                db.GetCollection("a").EnsureIndex("name", "$.name", true);
                db.GetCollection("a").Insert(Enumerable.Range(1, 40).Select(Row));
                db.Checkpoint();
            }
            using var legacy = ChecksumTestFiles.Copy(stream.ToArray());
            ChecksumTestFiles.MakeLegacy(legacy, new MemoryStream(), null);
            var bytes = legacy.ToArray();
            var cut = 0;
            for (var at = 0; at < bytes.Length; at += PAGE_SIZE)
            {
                if (bytes[at + BasePage.P_PAGE_TYPE] != (byte)PageType.Index) continue;
                var page = new IndexPage(new PageBuffer(bytes.Skip(at).Take(PAGE_SIZE).ToArray(), 0, 0));
                foreach (var node in page.GetUsedIndexs().Select(page.GetIndexNode).Where(x => x.Slot == 0 && !x.NextNode.IsEmpty))
                {
                    var slice = new BufferSlice(bytes, at, PAGE_SIZE);
                    slice.Write(PageAddress.Empty, slice.ReadUInt16(BasePage.CalcPositionAddr(node.Position.Index)) + NextNode);
                    cut++;
                }
            }
            cut.Should().Be(40);
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, bytes);

            using var repaired = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            var rows = repaired.GetCollection("a");
            foreach (var id in Enumerable.Range(1, 40)) rows.Find(Query.EQ("name", "name-" + id)).Single()["_id"].Should().Be(ID(id));
            rows.Delete(ID(7)).Should().BeTrue();
            rows.Insert(Row(7));
            rows.Count(Query.GTE("name", "name")).Should().Be(40);
            repaired.CollectionExists("_rebuild_errors").Should().BeFalse();
        }

        [Theory]
        [InlineData("name")]
        [InlineData("group")]
        [InlineData("upper")]
        [InlineData("tags")]
        public void An_index_in_the_slot_of_the_primary_key_gets_its_own(string index)
        {
            var source = new DamagedLegacyFile();
            var info = source.Collection(Rows).GetCollectionIndex(index);
            // The releases counted from slot 255 on to slot 0
            foreach (var address in source.Nodes(Rows, index).Select(x => x.Position).Concat(new[] { info.Head, info.Tail }).ToArray()) source.Segment(address)[0] = 0;
            var page = source.Page(source.CollectionPageID(Rows));
            page[DamagedLegacyFile.Find(page, (char)info.Slot + "\0" + index + "\0")] = 0;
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
                Found(rows, row).Should().Equal(0, 0, 0);
                rows.Insert(row);
                Found(rows, row).Should().Equal(1, 1, 1);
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
        [InlineData(null)]
        [InlineData("secret")]
        public void A_log_with_a_single_page_is_not_read_again_after_the_conversion(string password)
        {
            using var dataStream = new MemoryStream();
            using var logStream = new MemoryStream();
            byte[] data, log;
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = dataStream, LogStream = logStream, Password = password, CompactStorage = CompactStorageMode.Legacy })))
            {
                db.CheckpointSize = 20;
                db.GetCollection("a").EnsureIndex("v", "$.v");
                db.GetCollection("a").Insert(Enumerable.Range(1, 300).Select(x => new BsonDocument { ["_id"] = x, ["v"] = x, ["p"] = new string('p', 1000) }));
                db.Checkpoint();
                db.GetCollection("a").Update(new BsonDocument { ["_id"] = 7, ["v"] = 7, ["p"] = new string('q', 1000) }).Should().BeTrue();
                using var dataCopy = ChecksumTestFiles.Copy(dataStream.ToArray());
                using var logCopy = ChecksumTestFiles.Copy(logStream.ToArray());
                ChecksumTestFiles.MakeLegacy(dataCopy, logCopy, password);
                data = dataCopy.ToArray();
                log = logCopy.ToArray();
            }
            log.Length.Should().Be(password == null ? PAGE_SIZE : 2 * PAGE_SIZE);
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, data);
            File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), log);

            for (var open = 0; open < 2; open++)
            {
                using var db = Issue2953_Tests.Open(file.Filename, password, ConnectionType.Direct);
                var rows = db.GetCollection("a");
                for (var i = 0; i < 60; i++) rows.Insert(new BsonDocument { ["_id"] = 1000 * (open + 1) + i, ["v"] = i, ["p"] = new string('r', 1000) });
                rows.Count().Should().Be(300 + 60 * (open + 1));
                rows.FindById(7)["p"].AsString.Should().Be(new string('q', 1000));
            }
        }

        private static int[] Found(ILiteCollection<BsonDocument> rows, BsonDocument row) => new[]
        {
            rows.Find(Query.EQ("name", row["name"])).Count(),
            rows.Find(Query.EQ("group", row["group"])).Count(x => x["_id"] == row["_id"]),
            rows.Find($"$.tags[*] ANY = {row["tags"][0]}").Count(x => x["_id"] == row["_id"])
        };

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Pages_reserved_before_a_crash_do_not_hide_later_ones(bool legacy, bool checkpoint)
        {
            byte[] data, log;
            using (var dataStream = new MemoryStream())
            using (var logStream = new MemoryStream())
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = dataStream, LogStream = logStream, CompactStorage = legacy ? CompactStorageMode.Legacy : CompactStorageMode.Auto })))
            {
                db.GetCollection("a").Insert(Row(0));
                db.GetCollection("b").Insert(Row(0));
                db.Checkpoint();
                using var reserved = new ManualResetEventSlim();
                using var copied = new ManualResetEventSlim();
                var open = new Thread(() =>
                {
                    db.BeginTrans();
                    db.GetCollection("a").Insert(Enumerable.Range(1, 500).Select(Row));
                    reserved.Set();
                    copied.Wait();
                    db.Rollback();
                });
                open.Start();
                reserved.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
                db.GetCollection("b").Insert(Enumerable.Range(1, 100).Select(Row));
                data = dataStream.ToArray();
                log = logStream.ToArray();
                copied.Set();
                open.Join();
            }

            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            using (var dataCopy = ChecksumTestFiles.Copy(data))
            using (var logCopy = ChecksumTestFiles.Copy(log))
            {
                if (legacy) ChecksumTestFiles.MakeLegacy(dataCopy, logCopy, null);
                File.WriteAllBytes(file.Filename, dataCopy.ToArray());
                File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), legacy ? WithoutReservedPages(logCopy.ToArray()) : logCopy.ToArray());
            }
            if (checkpoint)
            {
                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                db.Checkpoint();
            }

            var options = new RebuildOptions();
            new RebuildService(new EngineSettings { Filename = file.Filename }).Rebuild(options, Collation.Default);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct))
            {
                db.GetCollection("a").Count().Should().Be(1);
                db.GetCollection("b").FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x).Should().Equal(Enumerable.Range(0, 101));
            }
            // Nothing tells a reserved page from a lost one
            options.Errors.Where(x => !x.Message.Contains("are blank or in neither file")).Should().BeEmpty();
            options.Errors.Count.Should().Be(legacy ? 1 : 0);

            BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["p"] = new string('p', 3000) };

            // The 5.x releases do not log the pages that another transaction reserved
            byte[] WithoutReservedPages(byte[] bytes)
            {
                var frames = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE));
                var kept = frames.Where(x => x[BasePage.P_PAGE_TYPE] != (byte)PageType.Empty).ToArray();
                kept.Last().ReadBool(BasePage.P_IS_CONFIRMED).Should().BeTrue();
                kept.Length.Should().BeLessThan((int)kept.Max(x => x.ReadUInt32(BasePage.P_PAGE_ID)) - data.Length / PAGE_SIZE);
                return kept.SelectMany(x => x.ToArray()).ToArray();
            }
        }

        [Fact]
        public void A_log_page_with_a_damaged_number_is_reported()
        {
            using var dataStream = new MemoryStream();
            using var logStream = new MemoryStream();
            byte[] data, log;
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = dataStream, LogStream = logStream, CompactStorage = CompactStorageMode.Legacy })))
            {
                db.GetCollection("a").Insert(new BsonDocument { ["_id"] = 1, ["p"] = "first" });
                db.Checkpoint();
                db.GetCollection("a").Insert(new BsonDocument { ["_id"] = 2, ["p"] = "second" });
                data = dataStream.ToArray();
                log = logStream.ToArray();
            }
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            using (var dataCopy = ChecksumTestFiles.Copy(data))
            using (var logCopy = ChecksumTestFiles.Copy(log))
            {
                ChecksumTestFiles.MakeLegacy(dataCopy, logCopy, null);
                var bytes = logCopy.ToArray();
                var pages = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE));
                var page = pages.Last(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Data);
                page.Write(0x01000000u + page.ReadUInt32(BasePage.P_PAGE_ID), BasePage.P_PAGE_ID);
                File.WriteAllBytes(file.Filename, dataCopy.ToArray());
                File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), bytes);
            }

            var options = new RebuildOptions();
            new RebuildService(new EngineSettings { Filename = file.Filename }).Rebuild(options, Collation.Default);

            options.Errors.Should().Contain(x => x.Message.StartsWith("The log has page "));
            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            rebuilt.GetCollection("a").FindById(1)["p"].AsString.Should().Be("first");
        }

        [Fact]
        public void A_damaged_collection_number_does_not_create_a_collection()
        {
            var source = new DamagedLegacyFile();
            source.Page(source.RowAddress(23).PageID).Write(7777u, BasePage.P_COL_ID);

            Verify(source, (db, errors) =>
            {
                db.GetCollectionNames().Should().BeEquivalentTo(Rows, Others, "_rebuild_errors");
                db.GetCollection(Rows).Count().Should().Be(DamagedLegacyFile.RowCount);
                errors.Should().ContainSingle().Which.Should().Contain("belongs to collection page");
            });
        }

        [Fact]
        public void A_damaged_number_of_an_index_page_does_not_create_a_collection()
        {
            var source = new DamagedLegacyFile();
            source.Page(source.Node(Rows, "_id", 23).Position.PageID).Write(7777u, BasePage.P_COL_ID);

            Verify(source, (db, errors) =>
            {
                db.GetCollectionNames().Should().NotContain(x => x.StartsWith("col_"));
                db.GetCollection(Rows).Count().Should().Be(DamagedLegacyFile.RowCount);
                errors.Should().NotContain(x => x.Contains("its documents are in"));
            });
        }

        [Fact]
        public void A_document_with_a_damaged_id_is_kept_and_reported()
        {
            var source = new DamagedLegacyFile();
            var row = source.RowBytes(23);
            row.Write(9999, DamagedLegacyFile.Find(row, "_id") + 4);

            Verify(source, (db, errors) =>
            {
                db.GetCollection(Rows).FindById(9999)["name"].Should().Be(DamagedLegacyFile.Row(23)["name"]);
                errors.Should().ContainSingle().Which.Should().EndWith("the primary key has another _id for it: 23");
            });
        }

        [Fact]
        public void A_document_whose_id_is_in_use_by_another_is_reported()
        {
            var source = new DamagedLegacyFile();
            // The scan misses row 23, and a node of the primary key names it 24
            source.RowBytes(23)[DataBlock.P_EXTEND] = 1;
            var node = source.NodeBytes("_id", 23);
            var row = source.RowBytes(23);
            node.Write(24, DamagedLegacyFile.KeyPosition(node) + 1);
            row.Write(24, DamagedLegacyFile.Find(row, "_id") + 4);

            Verify(source, (db, errors) =>
            {
                db.GetCollection(Rows).Count().Should().Be(DamagedLegacyFile.RowCount - 1);
                db.GetCollection(Rows).FindById(24).ToString().Should().Be(DamagedLegacyFile.Row(24).ToString());
                errors.Should().Contain(x => x.StartsWith("Document 24 at ") && x.EndsWith("is lost: another document has the same _id"));
            });
        }

        [Fact]
        public void The_rebuild_compares_ids_with_the_collation_of_the_new_file()
        {
            foreach (var collation in new[] { new Collation("en-US/None"), new Collation("en-US/IgnoreCase") })
            {
                var source = new DamagedLegacyFile();
                var bytes = source.Segment(source.Node(Others, "_id", "other-2").DataBlock);
                var at = DamagedLegacyFile.Find(bytes, "other-2");
                bytes[at] = (byte)'O';
                bytes[at + 6] = (byte)'3';
                using var file = new TempFile();
                using var backup = new Issue2953_Tests.BackupFile(file.Filename);
                source.Save(file.Filename, null);

                new RebuildService(new EngineSettings { Filename = file.Filename }).Rebuild(new RebuildOptions(), collation);

                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                db.GetCollection(Others).FindAll().Select(x => x["_id"].AsString).Contains("Other-3")
                    .Should().Be(collation.SortOptions == System.Globalization.CompareOptions.None);
            }
        }

        private static void Verify(DamagedLegacyFile source, Action<LiteDatabase, string[]> verify)
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            source.Header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            source.Save(file.Filename, null);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            verify(db, db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).ToArray());
        }
    }
}
