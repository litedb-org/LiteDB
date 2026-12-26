using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>Files that end too early, reads that fail, damage after the conversion, and Shared mode.</summary>
    public class Issue2953_Streams_Tests
    {
        private const string Rows = DamagedLegacyFile.Rows;

        [Theory]
        [InlineData(0)]
        [InlineData(100)]
        public void An_encrypted_file_that_lost_its_end_keeps_as_much_as_a_plain_one(int rest)
        {
            var pages = new DamagedLegacyFile().PageCount;

            for (var kept = 2; kept < pages; kept += rest == 0 ? 1 : 3)
            {
                var plain = Rebuilt(null);

                Rebuilt("secret").Should().Equal(plain, "both files have {0} pages", kept);

                string[] Rebuilt(string password)
                {
                    using var file = new TempFile();
                    using var backup = new Issue2953_Tests.BackupFile(file.Filename);
                    Cut(file.Filename, password, kept, rest);

                    var error = Record.Exception(() =>
                    {
                        using var db = Issue2953_Tests.Open(file.Filename, password, ConnectionType.Direct);
                        db.GetCollection(Rows).FindAll().Count();
                    });
                    if (error != null) Issue2953_Tests.AssertDamage(error);

                    using var rebuilt = Issue2953_Tests.Open(file.Filename, password, ConnectionType.Direct, autoRebuild: true);
                    return rebuilt.GetCollection(Rows).FindAll().Select(x => x.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                }
            }
        }

        [Fact]
        public void An_encrypted_file_without_its_free_pages_still_works()
        {
            using var file = new TempFile();
            Cut(file.Filename, "secret", 23, 0);
            Issue2953_Tests.Open(file.Filename, "secret", ConnectionType.Direct).Dispose();

            for (var i = 0; i < 2; i++)
            {
                using var db = Issue2953_Tests.Open(file.Filename, "secret", ConnectionType.Direct);
                db.GetCollection("new").Insert(new BsonDocument { ["a"] = 1 });
                db.GetCollection(Rows).FindAll().Count().Should().Be(DamagedLegacyFile.RowCount);
            }
        }

        private static void Cut(string filename, string password, int pages, int rest)
        {
            new DamagedLegacyFile().Save(filename, password);
            using var stream = new FileStream(filename, FileMode.Open);
            // The first page of an encrypted file has the salt
            stream.SetLength((long)(pages + (password == null ? 0 : 1)) * PAGE_SIZE + rest);
        }

        [Theory]
        [InlineData(ConnectionType.Direct, "read")]
        [InlineData(ConnectionType.Direct, "copy")]
        [InlineData(ConnectionType.Shared, "read")]
        [InlineData(ConnectionType.Shared, "copy")]
        [InlineData(ConnectionType.Shared, "read twice")]
        public void Damage_after_the_conversion_marks_the_file(ConnectionType connection, string operation)
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            // The copy gets most rows before the damaged one: more than a Shared connection reads ahead
            DamageConverted(file.Filename, operation == "copy" ? DamagedLegacyFile.RowCount : 23);

            using (var db = Issue2953_Tests.Open(file.Filename, null, connection))
            {
                var rows = db.GetCollection(Rows);
                Issue2953_Tests.AssertDamage(Record.Exception(() =>
                {
                    if (operation == "copy") db.GetCollection("copy").Insert(rows.FindAll());
                    else rows.FindAll().Count();
                }));
                if (operation == "read twice") Issue2953_Tests.AssertDamage(Record.Exception(() => rows.FindAll().Count()));
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(1);
            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, connection, autoRebuild: true);
            rebuilt.GetCollection(Rows).Count().Should().Be(DamagedLegacyFile.RowCount - 1);
        }

        [Fact]
        public void Damage_that_a_read_only_shared_connection_finds_changes_nothing()
        {
            using var file = new TempFile();
            DamageConverted(file.Filename);
            var bytes = File.ReadAllBytes(file.Filename);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared, readOnly: true))
            {
                Issue2953_Tests.AssertDamage(Record.Exception(() => db.GetCollection(Rows).FindAll().Count()));
            }

            File.ReadAllBytes(file.Filename).Should().Equal(bytes);
        }

        private static void DamageConverted(string filename, int id = 23)
        {
            var source = new DamagedLegacyFile();
            source.Save(filename, null);
            Issue2953_Tests.Open(filename, null, ConnectionType.Direct).Dispose();
            var bytes = File.ReadAllBytes(filename);
            Segment(bytes, source.RowAddress(id)).Write(-1, DataBlock.P_BUFFER);
            File.WriteAllBytes(filename, bytes);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_read_that_fails_once_always_stops_the_rebuild(bool compact)
        {
            var bytes = compact ? CompactFile() : new DamagedLegacyFile().Bytes;
            var failures = 0;

            for (; ; failures++)
            {
                using var stream = new Issue2953_Classification_Tests.FailingStream(bytes, failures + 1, typeof(IOException));
                var error = Record.Exception(() =>
                {
                    using var reader = new FileReaderV8(new EngineSettings { DataStream = stream, LogStream = new MemoryStream() }, new List<FileReaderError>());
                    reader.Open();
                    foreach (var collection in reader.GetCollections()) reader.GetDocuments(collection).Count();
                });

                if (!stream.Failed)
                {
                    error.Should().BeNull();
                    break;
                }

                error.Should().BeOfType<IOException>("read {0} failed", failures + 1);
            }

            failures.Should().BeGreaterThan(20);
        }

        [Fact]
        public void A_failing_read_of_a_compact_file_is_no_damage()
        {
            var bytes = CompactFile();
            var failures = 0;

            for (var read = 1; ; read++)
            {
                using var stream = new Issue2953_Classification_Tests.FailingStream(bytes, read, typeof(IOException));
                var error = Record.Exception(() =>
                {
                    using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, LogStream = new MemoryStream() }));
                    db.GetCollection(Rows).FindAll().Count();
                });

                if (!stream.Failed)
                {
                    error.Should().BeNull();
                    break;
                }
                if (error == null) continue; // a read that the engine can do without

                error.Should().BeOfType<IOException>("read {0} failed", read);
                failures++;
            }

            failures.Should().BeGreaterThan(5);
        }

        private static byte[] CompactFile()
        {
            using var stream = new MemoryStream();
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, LogStream = new MemoryStream(), CompactStorage = CompactStorageMode.Auto })))
            {
                db.GetCollection(Rows).Insert(Enumerable.Range(1, DamagedLegacyFile.RowCount).Select(DamagedLegacyFile.Row));
                db.Checkpoint();
            }
            return stream.ToArray();
        }

        [Theory]
        [InlineData("group", "$.group = 3")]
        [InlineData("group", "$.group IN [3, 4]")]
        [InlineData("group", "$.group >= 3")]
        [InlineData("group", "$.group <= 3")]
        [InlineData("group", "$.group != 5")]
        [InlineData("group", "$.group BETWEEN 2 AND 4")]
        [InlineData("name", "$.name LIKE 'name-02%'")]
        [InlineData("name", "$.name LIKE 'name%'")]
        public void A_circular_index_ends_every_query(string index, string where)
        {
            using var file = new TempFile();
            var source = new DamagedLegacyFile();
            source.Save(file.Filename, null);
            Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct).Dispose();
            var bytes = File.ReadAllBytes(file.Filename);
            MakeCircular(bytes, source.CollectionPageID(Rows), index, key => index == "name" ? key.AsString.StartsWith("name-02") : key == 3);
            File.WriteAllBytes(file.Filename, bytes);

            var query = Task.Run(() => Record.Exception(() =>
            {
                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                var rows = db.GetCollection(Rows).Query().Where(where);
                rows.GetPlan()["index"]["name"].AsString.Should().Be(index);
                foreach (var _ in rows.Select("$._id").ToEnumerable()) { }
            }));

            query.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the walk has a bound");
            Issue2953_Tests.AssertDamage(query.Result);
        }

        /// <summary>Link the last of these nodes to the first one, with valid checksums and links back.</summary>
        private static void MakeCircular(byte[] bytes, uint colID, string name, Func<BsonValue, bool> pick)
        {
            var slot = new CollectionPage(Buffer(colID)).GetCollectionIndex(name).Slot;
            var nodes = new Dictionary<PageAddress, IndexNode>();

            for (var pageID = 1u; pageID < bytes.Length / PAGE_SIZE; pageID++)
            {
                var buffer = Buffer(pageID);
                if (buffer[BasePage.P_PAGE_TYPE] != (byte)PageType.Index || buffer.ReadUInt32(BasePage.P_COL_ID) != colID) continue;
                var page = new IndexPage(buffer);
                foreach (var node in page.GetUsedIndexs().Select(page.GetIndexNode))
                {
                    if (node.Slot == slot && !node.DataBlock.IsEmpty && pick(node.Key)) nodes[node.Position] = node;
                }
            }

            var last = nodes.Values.Single(x => !nodes.ContainsKey(x.Next[0]));
            var first = nodes.Values.Single(x => !nodes.ContainsKey(x.Prev[0]));
            Link(last.Position, 17, first.Position);
            Link(first.Position, 12, last.Position);

            void Link(PageAddress from, int position, PageAddress to)
            {
                Segment(bytes, from).Write(to, position);
                PageChecksum.Write(new BufferSlice(bytes, (int)from.PageID * PAGE_SIZE, PAGE_SIZE));
            }

            PageBuffer Buffer(uint pageID) => new PageBuffer(bytes.Skip((int)pageID * PAGE_SIZE).Take(PAGE_SIZE).ToArray(), 0, 0);
        }

        private static BufferSlice Segment(byte[] bytes, PageAddress address)
        {
            var page = new BufferSlice(bytes, (int)address.PageID * PAGE_SIZE, PAGE_SIZE);
            return page.Slice(page.ReadUInt16(BasePage.CalcPositionAddr(address.Index)), page.ReadUInt16(BasePage.CalcLengthAddr(address.Index)));
        }

        [Theory]
        [InlineData(0L, 10 * 255u)]
        [InlineData(16_842_998L * PAGE_SIZE, 16_843_008u * 255)]
        [InlineData(16_843_100L * PAGE_SIZE, uint.MaxValue)]
        [InlineData(long.MaxValue / 2, uint.MaxValue)]
        public void The_bound_of_a_walk_never_overflows(long size, uint expected)
        {
            DiskService.GetMaxItemsCount(size).Should().Be(expected);
        }
    }
}
