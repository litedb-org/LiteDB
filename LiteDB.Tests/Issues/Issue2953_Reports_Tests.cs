using System;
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
    /// <summary>One damaged page or log frame: each lost document is in the report, and nothing healthy is.</summary>
    public class Issue2953_Reports_Tests
    {
        private const string Rows = DamagedLegacyFile.Rows;

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        public void Every_document_on_blank_pages_is_reported(int count)
        {
            var last = new DamagedLegacyFile().PageCount - 1;

            for (var first = 1u; first + count - 1 <= last; first++)
            {
                var source = new DamagedLegacyFile();
                for (var i = 0u; i < count; i++) source.Page(first + i).Clear(0, PAGE_SIZE);
                source.Header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
                using var file = new TempFile();
                using var backup = new Issue2953_Tests.BackupFile(file.Filename);
                source.Save(file.Filename, null);

                var errors = Rebuild(file.Filename);

                errors.Should().Contain(x => x.StartsWith(count + " pages up to LastPageID "), "page {0} is blank", first);
                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                var ids = db.GetCollectionNames().Where(x => x != "_rebuild_errors").SelectMany(x => db.GetCollection(x).FindAll().Select(y => y["_id"].ToString())).ToArray();
                if (count > 1) continue; // the key page of a document can be blank too

                foreach (var id in Enumerable.Range(1, DamagedLegacyFile.RowCount).Select(x => ((BsonValue)x).ToString())
                    .Concat(Enumerable.Range(1, DamagedLegacyFile.OtherCount).Select(x => ((BsonValue)("other-" + x)).ToString())).Except(ids))
                {
                    errors.Should().Contain(x => x.StartsWith($"Document {id} at "), "page {0} is blank", first);
                }
            }
        }

        [Fact]
        public void A_damaged_collection_number_of_a_continuation_page_costs_no_document()
        {
            byte[] healthy;
            using (var stream = new MemoryStream())
            {
                using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, LogStream = new MemoryStream(), CompactStorage = CompactStorageMode.Legacy })))
                {
                    db.GetCollection("a").Insert(Enumerable.Range(1, 3).Select(x => new BsonDocument { ["_id"] = x, ["p"] = new string('q', 40000) }));
                    db.Checkpoint();
                }
                using var legacy = ChecksumTestFiles.Copy(stream.ToArray());
                ChecksumTestFiles.MakeLegacy(legacy, new MemoryStream(), null);
                healthy = legacy.ToArray();
            }

            var pages = 0;
            for (var at = 0; at < healthy.Length; at += PAGE_SIZE)
            {
                if (healthy[at + BasePage.P_PAGE_TYPE] != (byte)PageType.Data) continue;
                pages++;
                var bytes = (byte[])healthy.Clone();
                new BufferSlice(bytes, at, PAGE_SIZE).Write(7777u, BasePage.P_COL_ID);
                using var file = new TempFile();
                using var backup = new Issue2953_Tests.BackupFile(file.Filename);
                File.WriteAllBytes(file.Filename, bytes);

                Rebuild(file.Filename).Should().NotBeEmpty();

                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                db.GetCollectionNames().Should().BeEquivalentTo("a", "_rebuild_errors");
                db.GetCollection("a").FindAll().Count(x => x["p"].AsString == new string('q', 40000)).Should().Be(3);
            }
            pages.Should().BeGreaterThan(10);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void An_id_that_an_update_wrote_in_another_case_is_no_damage(string password)
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password, Collation = new Collation("en-US/IgnoreCase") });
            var rows = db.GetCollection("a");
            rows.Insert(new BsonDocument { ["_id"] = "ABC" });
            rows.Insert(new BsonDocument { ["_id"] = new BsonDocument { ["k"] = "ABC" } });
            rows.Update(new BsonDocument { ["_id"] = "abc", ["v"] = 1 }).Should().BeTrue();
            rows.Update(new BsonDocument { ["_id"] = new BsonDocument { ["k"] = "abc" }, ["v"] = 1 }).Should().BeTrue();

            db.Rebuild();

            db.CollectionExists("_rebuild_errors").Should().BeFalse();
            rows.FindById("ABC")["v"].AsInt32.Should().Be(1);
        }

        [Theory]
        [InlineData("long")]
        [InlineData("document")]
        [InlineData("array")]
        [InlineData("double")]
        public void A_damaged_id_of_any_type_is_reported(string type)
        {
            // Neighbours of a large number are different ids, but releases found rounded doubles equal
            var ids = type == "long" ? new BsonValue[] { 9_000_000_000_000_001L, 9_000_000_000_000_002L } :
                type == "document" ? new BsonValue[] { new BsonDocument { ["k"] = 1 }, new BsonDocument { ["k"] = 2 } } :
                type == "array" ? new BsonValue[] { new BsonArray(1), new BsonArray(2) } :
                new BsonValue[] { 0.1 + 0.2, 0.3 };
            byte[] bytes;
            using (var stream = new MemoryStream())
            {
                using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, LogStream = new MemoryStream(), CompactStorage = CompactStorageMode.Legacy })))
                {
                    db.GetCollection("a").Insert(new BsonDocument { ["_id"] = ids[0] });
                    db.Checkpoint();
                }
                using var legacy = ChecksumTestFiles.Copy(stream.ToArray());
                ChecksumTestFiles.MakeLegacy(legacy, new MemoryStream(), null);
                bytes = legacy.ToArray();
            }
            var page = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE)).Single(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Data);
            var document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = ids[1] });
            Buffer.BlockCopy(document, 0, bytes, page.Offset + page.ReadUInt16(BasePage.CalcPositionAddr(0)) + DataBlock.P_BUFFER, document.Length);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            Rebuild(file.Filename).Count(x => x.Contains("the primary key has another _id for it")).Should().Be(type == "double" ? 0 : 1);
        }

        [Theory]
        [InlineData(BasePage.P_PAGE_ID)]
        [InlineData(BasePage.P_TRANSACTION_ID)]
        public void A_damaged_log_frame_never_loses_a_document_without_a_report(int position)
        {
            byte[] data, log;
            using (var dataStream = new MemoryStream())
            using (var logStream = new MemoryStream())
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = dataStream, LogStream = logStream, CompactStorage = CompactStorageMode.Legacy })))
            {
                var rows = db.GetCollection("a");
                rows.EnsureIndex("k", "$.k");
                rows.Insert(Enumerable.Range(1, 50).Select(Row));
                db.Checkpoint();
                rows.Insert(Enumerable.Range(51, 15).Select(Row));
                rows.Delete(3);
                rows.Insert(Enumerable.Range(66, 5).Select(Row));
                using var dataCopy = ChecksumTestFiles.Copy(dataStream.ToArray());
                using var logCopy = ChecksumTestFiles.Copy(logStream.ToArray());
                ChecksumTestFiles.MakeLegacy(dataCopy, logCopy, null);
                data = dataCopy.ToArray();
                log = logCopy.ToArray();
            }

            // A damaged confirmation looks like the end of an unfinished transaction
            for (var at = 0; at < log.Length; at += PAGE_SIZE)
            {
                if (log[at + BasePage.P_IS_CONFIRMED] != 0) continue;
                foreach (var value in position == BasePage.P_PAGE_ID ? Enumerable.Range(0, 12).Select(x => (uint)x) : new[] { 0u, 99u })
                {
                    var bytes = (byte[])log.Clone();
                    var frame = new BufferSlice(bytes, at, PAGE_SIZE);
                    if (frame.ReadUInt32(position) == value) continue;
                    frame.Write(value, position);
                    using var file = new TempFile();
                    using var backup = new Issue2953_Tests.BackupFile(file.Filename);
                    File.WriteAllBytes(file.Filename, data);
                    File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), bytes);

                    var errors = Rebuild(file.Filename);

                    using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                    var ids = db.GetCollectionNames().Where(x => x != "_rebuild_errors").SelectMany(x => db.GetCollection(x).FindAll()).Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();
                    var want = Enumerable.Range(1, 70).Where(x => x != 3).ToArray();
                    ids.Except(want).Should().BeEmpty("frame {0} got {1}", at / PAGE_SIZE, value);
                    // Without the collection page a lost document is named by its damaged block
                    foreach (var id in want.Except(ids)) errors.Should().Contain(x => x.Contains($"Document {id} ") || x.Contains("in data block"), "frame {0} got {1}", at / PAGE_SIZE, value);
                }
            }

            BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["k"] = id % 7, ["p"] = new string('p', id % 10 == 0 ? 9000 : 300) };
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void Writes_between_the_rows_of_page_list_are_no_damage(ConnectionType type)
        {
            using var file = new TempFile();
            using (var db = Issue2953_Tests.Open(file.Filename, null, type))
            {
                var col = db.GetCollection("a");
                col.Insert(Enumerable.Range(1, 60).Select(x => Row(x, 1000)));
                foreach (var id in new[] { 5, 17, 29, 41 }) col.Delete(id);

                db.BeginTrans();
                col.Update(Row(1, 900));
                using (var reader = db.Execute("SELECT $ FROM $page_list"))
                {
                    var rows = 0;
                    while (reader.Read() && ++rows < 1000)
                    {
                        if (rows != 2) continue;
                        foreach (var size in new[] { 2500, 1000 })
                            foreach (var id in Enumerable.Range(1, 60).Reverse()) col.Update(Row(id, size));
                    }
                    rows.Should().BeInRange(2, 999);
                }
                db.Commit();
                col.Count().Should().Be(56);
            }
            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);

            static BsonDocument Row(int id, int size) => new BsonDocument { ["_id"] = id, ["pad"] = new byte[size] };
        }

        [Fact]
        public void A_free_list_that_starts_at_a_missing_page_is_left_out()
        {
            var source = new DamagedLegacyFile();
            var last = source.PageCount;
            source.Header.Write(last, HeaderPage.P_LAST_PAGE_ID);
            source.Header.Write(last, HeaderPage.P_FREE_EMPTY_PAGE_ID);
            using var stream = new MemoryStream(source.Bytes);
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, LogStream = new MemoryStream(), ReadOnly = true, LegacyIndexScan = true }));

            // It can be a page that this snapshot cannot see yet, so the list only ends there
            db.Execute("SELECT $ FROM $page_list").ToArray().Should().NotBeEmpty();

            using var file = new TempFile();
            source.Save(file.Filename, null);
            using var writer = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            writer.GetCollection("new").Insert(new BsonDocument());
            writer.GetCollection("new").Count().Should().Be(1);
            writer.GetCollection(DamagedLegacyFile.Rows).Count().Should().Be(DamagedLegacyFile.RowCount);
        }

        [Theory]
        [InlineData(BasePage.P_PAGE_TYPE, 9)]
        [InlineData(BasePage.P_COL_ID, 99)]
        [InlineData(BasePage.P_COL_ID, -1)]
        [InlineData(BasePage.P_ITEMS_COUNT, 0)]
        [InlineData(BasePage.P_HIGHEST_INDEX, 255)]
        public void A_document_whose_id_was_updated_in_another_case_stays_in_its_collection(int position, int value)
        {
            var collation = new Collation("en-US/IgnoreCase");
            var bytes = Legacy(db =>
            {
                db.GetCollection("b").Insert(new BsonDocument { ["_id"] = 1, ["p"] = new string('x', 5000) });
                db.GetCollection("a").Insert(new BsonDocument { ["_id"] = "ABC" });
                db.GetCollection("a").Update(new BsonDocument { ["_id"] = "abc", ["v"] = 1 }).Should().BeTrue();
            }, collation);
            var pages = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE))
                .Where(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Data).ToArray();
            // -1: the number of the other collection
            pages[1][position] = (byte)(value < 0 ? pages[0].ReadUInt32(BasePage.P_COL_ID) : (uint)value);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            Rebuild(file.Filename, collation).Should().NotBeEmpty();

            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            rebuilt.GetCollection("a").FindAll().Select(x => x["_id"].AsString).Should().Equal("abc");
            rebuilt.GetCollection("b").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
            rebuilt.GetCollectionNames().Should().BeEquivalentTo("a", "b", "_rebuild_errors");
        }

        [Fact]
        public void An_automatic_rebuild_compares_ids_with_the_collation_of_the_file()
        {
            var bytes = Legacy(db => db.GetCollection("a").Insert(new BsonDocument { ["_id"] = "qwertz" }), new Collation("en-US/None"));
            var page = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE)).Single(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Data);
            page[DamagedLegacyFile.Find(page, "qwertz")] = (byte)'Q';
            bytes[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, AutoRebuild = true });

            db.GetCollection("_rebuild_errors").Count("$.message LIKE '%the primary key has another _id for it%'").Should().Be(1);
        }

        [Fact]
        public void A_rebuild_to_another_collation_compares_ids_with_the_old_one()
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Collation = new Collation("en-US/IgnoreCase") });
            db.GetCollection("a").Insert(new BsonDocument { ["_id"] = "ABC" });
            db.GetCollection("a").Update(new BsonDocument { ["_id"] = "abc" }).Should().BeTrue();

            db.Rebuild(new RebuildOptions { Collation = new Collation("en-US/None") });

            db.CollectionExists("_rebuild_errors").Should().BeFalse();
            db.GetCollection("a").FindById("abc")["_id"].AsString.Should().Be("abc");
            db.Collation.SortOptions.Should().Be(System.Globalization.CompareOptions.None);
        }

        [Fact]
        public void A_collation_that_makes_two_ids_equal_is_refused_also_after_a_change_of_case()
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Collation = new Collation("en-US/IgnoreCase") }))
            {
                db.GetCollection("a").Insert(new[] { new BsonDocument { ["_id"] = "ABC" }, new BsonDocument { ["_id"] = "\u00e4bc" } });
                db.GetCollection("a").Update(new BsonDocument { ["_id"] = "abc" }).Should().BeTrue();

                Record.Exception(() => db.Rebuild(new RebuildOptions { Collation = new Collation("en-US/IgnoreCase, IgnoreNonSpace") }))
                    .Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            }

            using var again = new LiteDatabase(file.Filename);
            again.GetCollection("a").Count().Should().Be(2);
        }

        [Theory]
        [InlineData("ABC")]
        [InlineData("abc")]
        public void A_kept_document_is_not_called_lost_when_its_key_leads_elsewhere(string id)
        {
            var collation = new Collation("en-US/IgnoreCase");
            var bytes = Legacy(db =>
            {
                db.GetCollection("a").Insert(new BsonDocument { ["_id"] = "ABC" });
                db.GetCollection("a").Update(new BsonDocument { ["_id"] = id, ["v"] = 1 }).Should().BeTrue();
            }, collation);
            foreach (var page in Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE)).Where(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Index))
            {
                var node = new IndexPage(new PageBuffer(page.ToArray(), 0, 0)).GetUsedIndexs().SelectPlain(x => page.ReadUInt16(BasePage.CalcPositionAddr(x)))
                    .Single(x => page.ReadUInt32(x + 2) != uint.MaxValue);
                page.Write(77u, node + 2);
            }
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            Rebuild(file.Filename, collation).Should().ContainSingle().Which.Should().Contain("is kept from another place");

            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            rebuilt.GetCollection("a").FindAll().Single()["_id"].AsString.Should().Be(id);
        }

        [Theory]
        [InlineData("ABD", "ABC", true)]
        [InlineData("abd", "abc", true)]
        [InlineData("ABD", "ABC", false)]
        [InlineData("abd", "abc", false)]
        public void A_damaged_id_never_replaces_the_document_that_has_it_by_right(string id, string damaged, bool rewritten)
        {
            var collation = new Collation("en-US/IgnoreCase");
            var bytes = Legacy(db =>
            {
                db.GetCollection("a").Insert(new BsonDocument { ["_id"] = id, ["v"] = 1 });
                db.GetCollection("a").Insert(new BsonDocument { ["_id"] = "ABC", ["v"] = 2 });
                if (rewritten) db.GetCollection("a").Update(new BsonDocument { ["_id"] = "abc", ["v"] = 3 }).Should().BeTrue();
            }, collation);
            var page = DataPages(bytes).Single();
            page[DamagedLegacyFile.Find(page, id) + 2] = (byte)damaged[2];
            // Only the primary key still leads to the second document
            if (!rewritten) page[page.ReadUInt16(BasePage.CalcPositionAddr(1)) + DataBlock.P_EXTEND] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            var errors = Rebuild(file.Filename, collation);

            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            // Without the scan, the damaged one is found first and nothing tells yet that it is wrong
            rebuilt.GetCollection("a").FindAll().Single()["v"].AsInt32.Should().Be(rewritten ? 3 : 1);
            errors.Should().Contain(x => x.Contains(rewritten ? $"Document \"{id}\" at " : "Document \"ABC\" at ") && x.Contains("is lost: "));
        }

        [Fact]
        public void Damage_of_a_document_with_an_updated_id_is_reported_once()
        {
            var collation = new Collation("en-US/IgnoreCase");
            var bytes = Legacy(db =>
            {
                db.GetCollection("a").Insert(new BsonDocument { ["_id"] = "ABC", ["p"] = new string('p', 9000) });
                db.GetCollection("a").Update(new BsonDocument { ["_id"] = "abc", ["p"] = new string('q', 9000) }).Should().BeTrue();
            }, collation);
            var page = DataPages(bytes).Single(x => x[x.ReadUInt16(BasePage.CalcPositionAddr(0)) + DataBlock.P_EXTEND] == 1);
            page.Write(7777u, BasePage.P_COL_ID);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            Rebuild(file.Filename, collation).Count(x => x.Contains("is kept in spite of damage")).Should().Be(1);
        }

        [Fact]
        public void Documents_under_the_content_of_another_page_are_named()
        {
            var bytes = Legacy(db => db.GetCollection("a").Insert(Enumerable.Range(1, 50)
                .Select(x => new BsonDocument { ["_id"] = x, ["p"] = new string('p', x <= 30 ? 500 : 1800) })), Collation.Default);
            var pages = DataPages(bytes);
            var target = pages.OrderByDescending(x => x[BasePage.P_HIGHEST_INDEX]).First();
            var source = pages.OrderBy(x => x[BasePage.P_HIGHEST_INDEX]).First();
            var first = Enumerable.Range(0, target[BasePage.P_HIGHEST_INDEX] + 1).Select(x => ID(target, x)).ToArray();
            var kept = source[BasePage.P_HIGHEST_INDEX] + 1;
            var pageID = target.ReadUInt32(BasePage.P_PAGE_ID);
            Buffer.BlockCopy(source.ToArray(), 0, bytes, target.Offset, PAGE_SIZE);
            target.Write(pageID, BasePage.P_PAGE_ID);
            // Ids that nobody has, or the duplicates would tell
            for (var i = 0; i < kept; i++) target.Write(9000 + i, IDPosition(target, i));
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            var errors = Rebuild(file.Filename);

            first.Length.Should().BeGreaterThan(kept);
            foreach (var id in first.Skip(kept)) errors.Should().Contain(x => x.StartsWith($"Document {id} at ") && x.Contains("holds the documents of another page"));

            int ID(BufferSlice page, int index) => page.ReadInt32(IDPosition(page, index));
            int IDPosition(BufferSlice page, int index)
            {
                var at = page.ReadUInt16(BasePage.CalcPositionAddr((byte)index));
                return at + DamagedLegacyFile.Find(page.Slice(at, PAGE_SIZE - at), "_id\0") + 4;
            }
        }

        [Fact]
        public void A_second_key_of_a_kept_document_that_leads_nowhere_is_not_called_lost()
        {
            var source = new DamagedLegacyFile();
            var node = source.NodeBytes("_id", 23);
            node.Write(24, DamagedLegacyFile.KeyPosition(node) + 1);
            node.Write(77u, 2);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            source.Save(file.Filename, null);

            Rebuild(file.Filename).Should().ContainSingle(x => x.StartsWith("The primary key leads to document 24 at ") && x.Contains("is kept from another place"))
                .And.NotContain(x => x.Contains("is lost"));

            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            rebuilt.GetCollection(Rows).Count().Should().Be(DamagedLegacyFile.RowCount);
        }

        [Fact]
        public void Documents_in_a_torn_slot_table_are_named()
        {
            var source = new DamagedLegacyFile();
            var pageID = source.RowAddress(23).PageID;
            var rows = source.RowsOnPage(pageID).Where(x => source.RowAddress(x).PageID == pageID).ToArray();
            source.Page(pageID).Clear(PAGE_SIZE - 512, 512);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            source.Save(file.Filename, null);

            var errors = Rebuild(file.Filename);

            rows.Length.Should().BeGreaterThan(3);
            foreach (var id in rows) errors.Should().Contain(x => x.StartsWith($"Document {id} at ") && x.Contains("is lost"));
        }

        internal static BufferSlice[] DataPages(byte[] bytes) =>
            Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE))
                .Where(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Data).ToArray();

        internal static byte[] Legacy(Action<LiteDatabase> fill, Collation collation)
        {
            using var stream = new MemoryStream();
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, LogStream = new MemoryStream(), CompactStorage = CompactStorageMode.Legacy, Collation = collation })))
            {
                fill(db);
                db.Checkpoint();
            }
            using var legacy = ChecksumTestFiles.Copy(stream.ToArray());
            ChecksumTestFiles.MakeLegacy(legacy, new MemoryStream(), null);
            return legacy.ToArray();
        }

        internal static string[] Rebuild(string filename, Collation collation = null)
        {
            var options = new RebuildOptions();
            new RebuildService(new EngineSettings { Filename = filename }).Rebuild(options, collation ?? Collation.Default);
            return options.Errors.Select(x => x.Message).ToArray();
        }
    }
}
