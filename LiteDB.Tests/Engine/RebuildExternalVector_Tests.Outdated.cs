using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Engine
{
    // Vector pages that are older than the data pages, and reads that fail
    public partial class RebuildExternalVector_Tests
    {
        [Theory]
        [InlineData(false, false, 7_000)]
        [InlineData(true, false, 7_000)]
        [InlineData(false, true, 7_000)]
        [InlineData(true, false, 6_976)] // shorter than an external vector
        [InlineData(true, false, 1_996 * sizeof(float))] // the longest vector inside a node
        [InlineData(true, false, 8_001)] // not a whole number of values
        [InlineData(false, true, External * sizeof(float))] // exactly as the vectors
        [InlineData(false, true, 8_028)] // as a vector, but not as those of the index
        [InlineData(true, false, 9_000)] // two blocks
        public void Outdated_vector_pages_lose_no_document(bool outdatedIndex, bool damagedIndex, int bytes)
        {
            ReplaceTwoVectors(bytes, outdatedIndex);
            if (damagedIndex) Damage(PageType.Index);

            Read(out var errors).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 4, 5, 100, 101, 102, 103, 104, 105 });
            errors.Any().Should().Be(outdatedIndex || damagedIndex);
        }

        [Theory]
        [InlineData((byte)PageType.VectorIndex, PAGE_SIZE)]
        [InlineData((byte)PageType.VectorIndex, 1)]
        [InlineData((byte)PageType.VectorIndex, 172)] // length field fits, external pointer does not
        [InlineData((byte)PageType.VectorIndex, 176)] // one byte less than the external pointer needs
        [InlineData((byte)PageType.Index, 1)]
        [InlineData((byte)PageType.Index, 22)] // one byte less than the shortest node
        public void Damaged_index_slot_prevents_stale_references_from_hiding_documents(byte type, int length)
        {
            ReplaceTwoVectors(External * sizeof(float), outdatedIndex: true);

            // Keep the earlier stale references readable and the page checksum valid.
            var bytes = File.ReadAllBytes(Filename);
            var page = new BufferSlice(bytes, (int)PagesOf((PageType)type).Last() * PAGE_SIZE, PAGE_SIZE);
            page.Write((ushort)length, BasePage.CalcLengthAddr(page.ReadByte(BasePage.P_HIGHEST_INDEX)));
            PageChecksum.Write(page);
            File.WriteAllBytes(Filename, bytes);

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var documents = Read(out var errors);
                documents.Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 4, 5, 100, 101, 102, 103, 104, 105 });
                foreach (var id in Enumerable.Range(100, 6))
                {
                    documents.Single(x => x["_id"] == id).Equals(Sized(id, External * sizeof(float))).Should().BeTrue();
                }
                errors.Should().ContainSingle(x => x.Message.Contains("entries of the page could not be read"));
                errors.Should().ContainSingle(x => x.Message.Contains("were recovered from data blocks without a clear owner"));
            }

            File.ReadAllBytes(Filename).Should().Equal(bytes);
        }

        [Theory]
        [InlineData((byte)PageType.Index, "no highest slot")]
        [InlineData((byte)PageType.Index, "no items")]
        [InlineData((byte)PageType.Index, "lower highest slot")]
        [InlineData((byte)PageType.Index, "cleared slot")]
        [InlineData((byte)PageType.VectorIndex, "no highest slot")]
        [InlineData((byte)PageType.VectorIndex, "no items")]
        [InlineData((byte)PageType.VectorIndex, "lower highest slot")]
        [InlineData((byte)PageType.VectorIndex, "cleared slot")]
        public void Page_whose_item_count_contradicts_its_slots_is_reported_and_hides_no_document(byte type, string damage)
        {
            ReplaceTwoVectors(External * sizeof(float), outdatedIndex: true);
            var bytes = File.ReadAllBytes(Filename);
            var id = PagesOf((PageType)type).Last();
            var page = new BufferSlice(bytes, (int)id * PAGE_SIZE, PAGE_SIZE);
            var highest = page.ReadByte(BasePage.P_HIGHEST_INDEX);
            page.ReadByte(BasePage.P_ITEMS_COUNT).Should().BeGreaterThan(0);

            if (damage == "no highest slot") page.Write(byte.MaxValue, BasePage.P_HIGHEST_INDEX);
            else if (damage == "no items") page.Write((byte)0, BasePage.P_ITEMS_COUNT);
            else if (damage == "lower highest slot") page.Write((byte)(highest == 0 ? byte.MaxValue : highest - 1), BasePage.P_HIGHEST_INDEX);
            else page.Write((ushort)0, BasePage.CalcPositionAddr(highest));

            PageChecksum.Write(page);
            File.WriteAllBytes(Filename, bytes);

            Read(out var errors).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 4, 5, 100, 101, 102, 103, 104, 105 });
            errors.Should().ContainSingle(x => x.PageID == id).Which.Message.Should().Contain("slots in use");
        }

        [Fact]
        public void Shortest_nodes_are_no_damage()
        {
            using (var db = new LiteDatabase(Filename))
            {
                Fill(db);
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("missing", "$.missing"); // null keys
                rows.EnsureIndex("small", "$.small", new VectorIndexOptions(1));
                rows.Insert(new BsonDocument { ["_id"] = 11, ["small"] = new BsonVector(new[] { 1f }) });
            }

            var bytes = File.ReadAllBytes(Filename);
            ShortestSlot(bytes, PageType.Index).Should().Be(IndexNode.MIN_LENGTH);
            ShortestSlot(bytes, PageType.VectorIndex).Should().Be(VectorIndexNode.GetLength(1, out _));

            Read(out var errors).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 11));
            errors.Should().BeEmpty();
        }

        private int ShortestSlot(byte[] bytes, PageType type) => PagesOf(type).SelectMany(id =>
        {
            var page = new BufferSlice(bytes, (int)id * PAGE_SIZE, PAGE_SIZE);
            return Enumerable.Range(0, page.ReadByte(BasePage.P_HIGHEST_INDEX) + 1)
                .Where(i => page.ReadUInt16(BasePage.CalcPositionAddr((byte)i)) != 0)
                .Select(i => (int)page.ReadUInt16(BasePage.CalcLengthAddr((byte)i)));
        }).Min();

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Damaged_collection_page_prevents_stale_references_from_hiding_documents(bool validChecksum)
        {
            ReplaceTwoVectors(External * sizeof(float), outdatedIndex: true);
            var collection = PagesOf(PageType.Collection).Single();
            Damage(PageType.Collection, validChecksum);

            var errors = new System.Collections.Generic.List<FileReaderError>();
            using var reader = new FileReaderV8(new EngineSettings { Filename = Filename }, errors);
            reader.Open();
            var reported = errors.Count(x => x.PageID == collection);
            reported.Should().BeGreaterThan(0);

            reader.GetDocuments("rows").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(
                new[] { 1, 4, 5, 100, 101, 102, 103, 104, 105 });
            errors.Count(x => x.PageID == collection && !x.Message.Contains("were recovered from")).Should().Be(reported, "the same damage is reported only when the file is opened");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Damaged_vector_metadata_prevents_stale_references_from_hiding_documents(bool afterOpening)
        {
            ReplaceTwoVectors(External * sizeof(float), outdatedIndex: true);
            var bytes = File.ReadAllBytes(Filename);
            var collection = PagesOf(PageType.Collection).Single();
            if (!afterOpening) ClearDimensions(bytes, collection);

            var errors = new System.Collections.Generic.List<FileReaderError>();
            using var stream = new MemoryStream(bytes);
            using var log = new MemoryStream();
            using var reader = new FileReaderV8(new EngineSettings { DataStream = stream, LogStream = log }, errors);
            reader.Open();
            if (afterOpening) ClearDimensions(bytes, collection);

            reader.GetDocuments("rows").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(
                new[] { 1, 4, 5, 100, 101, 102, 103, 104, 105 });
            errors.Should().ContainSingle(x => x.PageID == collection && !x.Message.Contains("were recovered from"))
                .Which.Message.Should().Contain(afterOpening ? "the entry of 'v' stores 0 dimensions" : "'v' has no vector metadata");
            errors.Should().ContainSingle(x => x.Message.Contains("were recovered from data blocks without a clear owner"));
        }

        [Theory]
        [InlineData((byte)PageType.Index)]
        [InlineData((byte)PageType.VectorIndex)]
        [InlineData((byte)PageType.Collection)]
        [InlineData((byte)PageType.Data)] // vector metadata, see below
        public void Damage_of_one_collection_does_not_turn_vectors_of_another_into_documents(byte damage)
        {
            // a vector whose bytes are a document
            var content = new BsonDocument { ["_id"] = 999, ["text"] = "" };
            content["text"] = new string('>', External * sizeof(float) - BsonSerializer.Serialize(content).Length);
            var values = new float[External];
            Buffer.BlockCopy(BsonSerializer.Serialize(content), 0, values, 0, External * sizeof(float));

            using (var db = new LiteDatabase(Filename))
            {
                foreach (var name in new[] { "damaged", "rows" })
                {
                    var rows = db.GetCollection(name);
                    rows.EnsureIndex("v", "$.v", new VectorIndexOptions(External));
                    rows.Insert(new BsonDocument { ["_id"] = 1, ["v"] = new BsonVector(name == "rows" ? values : Values(1, External)) });
                }
            }

            var bytes = File.ReadAllBytes(Filename);
            var errors = new System.Collections.Generic.List<FileReaderError>();
            using var stream = new MemoryStream(bytes);
            using var log = new MemoryStream();
            using var reader = new FileReaderV8(new EngineSettings { DataStream = stream, LogStream = log }, errors);
            reader.Open();
            errors.Should().BeEmpty();

            var type = damage == (byte)PageType.Data ? PageType.Collection : (PageType)damage;
            var first = PagesOf(type).First(); // the pages of the first collection come first
            var page = new BufferSlice(bytes, (int)first * PAGE_SIZE, PAGE_SIZE);
            if (damage == (byte)PageType.Data) ClearDimensions(bytes, first);
            else if (type == PageType.Collection) bytes[first * PAGE_SIZE + PAGE_SIZE / 2] ^= 0xff;
            else
            {
                page.Write((ushort)1, BasePage.CalcLengthAddr(page.ReadByte(BasePage.P_HIGHEST_INDEX)));
                PageChecksum.Write(page);
            }

            reader.GetCollections().First().Should().Be("damaged");
            reader.GetDocuments("damaged").Select(x => x["_id"].AsInt32).Should().Equal(1);
            errors.Should().ContainSingle(x => x.PageID == first, "else this test shows nothing");

            reader.GetDocuments("rows").Select(x => x["_id"].AsInt32).Should().Equal(1);
            errors.Should().ContainSingle(x => x.Message.StartsWith("1 data block(s) of 'rows' were left out as vectors, because"));
        }

        /// <summary>The checksum stays valid, and the page can still be read as a collection.</summary>
        private static void ClearDimensions(byte[] bytes, uint collection)
        {
            var page = new BufferSlice(bytes, (int)collection * PAGE_SIZE, PAGE_SIZE);
            // the vector section follows the list of indexes: name, slot, dimensions
            var name = Enumerable.Range(CollectionPage.P_INDEXES, PAGE_SIZE - CollectionPage.P_INDEXES - 5)
                .Last(i => page.ReadByte(i) == 'v' && page.ReadByte(i + 1) == 0 && page.ReadUInt16(i + 3) == External);
            page.Write((ushort)0, name + 3);
            PageChecksum.Write(page);
        }

        [Fact]
        public void Collection_checksum_failure_after_open_prevents_stale_references_from_hiding_documents()
        {
            ReplaceTwoVectors(External * sizeof(float), outdatedIndex: true);
            var bytes = File.ReadAllBytes(Filename);
            var collection = PagesOf(PageType.Collection).Single();
            var errors = new System.Collections.Generic.List<FileReaderError>();
            using var stream = new MemoryStream(bytes);
            using var log = new MemoryStream();
            using var reader = new FileReaderV8(new EngineSettings { DataStream = stream, LogStream = log }, errors);
            reader.Open();
            bytes[collection * PAGE_SIZE + PAGE_SIZE / 2] ^= 0xff;

            reader.GetDocuments("rows").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(
                new[] { 1, 4, 5, 100, 101, 102, 103, 104, 105 });
            errors.Should().Contain(x => x.PageID == collection && x.Message.ToLowerInvariant().Contains("checksum"));
            errors.Should().ContainSingle(x => x.Message.Contains("were recovered from data blocks without a clear owner"));
        }

        [Fact]
        public void Document_that_equals_a_vector_for_all_outdated_pages_is_reported()
        {
            ReplaceTwoVectors(External * sizeof(float), outdatedIndex: true);

            var ids = Read(out var errors).Select(x => x["_id"].AsInt32).ToList();

            var missing = new[] { 1, 4, 5, 100, 101, 102, 103, 104, 105 }.Except(ids).Count();
            missing.Should().BeGreaterThan(0, "else this test shows nothing");
            errors.Should().ContainSingle(x => x.Message.StartsWith($"{missing} data block(s) of 'rows' were left out as vectors, because"));
        }

        /// <summary>New documents of this size take the blocks of deleted vectors, then older pages come back.</summary>
        private void ReplaceTwoVectors(int bytes, bool outdatedIndex)
        {
            using (var db = new LiteDatabase(Filename))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("v", "$.v", new VectorIndexOptions(External));
                for (var i = 1; i <= 5; i++) rows.Insert(new BsonDocument { ["_id"] = i, ["v"] = new BsonVector(Values(i, External)) });
            }

            var before = File.ReadAllBytes(Filename);

            // The new rows take the blocks of the deleted vectors.
            using (var db = new LiteDatabase(Filename))
            {
                var rows = db.GetCollection("rows");
                rows.Delete(2);
                rows.Delete(3);
                for (var i = 100; i < 106; i++) rows.Insert(Sized(i, bytes));
            }

            Restore(before, x => x == PageType.VectorIndex || outdatedIndex && (x == PageType.Index || x == PageType.Collection));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public void Document_in_the_place_of_a_vector_is_kept_when_one_index_page_is_damaged(bool onlySlots, bool afterOpening)
        {
            using (var db = new LiteDatabase(Filename))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("v", "$.v", new VectorIndexOptions(External));
                for (var i = 1; i <= 5; i++) rows.Insert(new BsonDocument { ["_id"] = i, ["v"] = new BsonVector(Values(i, External)) });
                rows.Insert(Enumerable.Range(1_000, 400).Select(i => new BsonDocument { ["_id"] = i }));
            }

            var before = File.ReadAllBytes(Filename);

            // The documents of the two vectors stay, the vectors go, and the new entries are in the last index page.
            using (var db = new LiteDatabase(Filename))
            {
                var rows = db.GetCollection("rows");
                for (var i = 2; i <= 3; i++) rows.Update(new BsonDocument { ["_id"] = i });
                for (var i = 2_000; i < 2_006; i++) rows.Insert(Sized(i, External * sizeof(float)));
            }

            Restore(before, x => x == PageType.VectorIndex);
            var pages = PagesOf(PageType.Index).ToList();
            pages.Count.Should().BeGreaterThan(1);
            if (!afterOpening) Damage(PageType.Index, onlySlots, pages.Last());

            var bytes = File.ReadAllBytes(Filename);
            var errors = new System.Collections.Generic.List<FileReaderError>();
            using var stream = new MemoryStream(bytes);
            using var log = new MemoryStream();
            using var reader = new FileReaderV8(new EngineSettings { DataStream = stream, LogStream = log }, errors);
            reader.Open();
            if (afterOpening) bytes[pages.Last() * PAGE_SIZE + PAGE_SIZE / 2] ^= 0xff; // the second read of the page differs

            reader.GetDocuments("rows").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(
                Enumerable.Range(1, 5).Concat(Enumerable.Range(1_000, 400)).Concat(Enumerable.Range(2_000, 6)));
            errors.Should().NotBeEmpty();
        }

        [Fact]
        public void Document_in_the_place_of_a_vector_is_kept_when_the_index_is_older_but_knows_that_the_vector_is_gone()
        {
            using (var db = new LiteDatabase(Filename))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("v", "$.v", new VectorIndexOptions(External));
                for (var i = 1; i <= 5; i++) rows.Insert(new BsonDocument { ["_id"] = i, ["v"] = new BsonVector(Values(i, External)) });
            }

            var oldest = File.ReadAllBytes(Filename);

            using (var db = new LiteDatabase(Filename))
            {
                for (var i = 2; i <= 3; i++) db.GetCollection("rows").Delete(i);
            }

            var older = File.ReadAllBytes(Filename);

            using (var db = new LiteDatabase(Filename))
            {
                for (var i = 100; i < 106; i++) db.GetCollection("rows").Insert(Sized(i, External * sizeof(float)));
            }

            Restore(older, x => x == PageType.Index);
            Restore(oldest, x => x == PageType.VectorIndex);

            Read(out var errors).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 4, 5, 100, 101, 102, 103, 104, 105 });
            errors.Should().ContainSingle(x => x.Message.Contains("were recovered from data blocks without a clear owner"));
        }

        [Fact]
        public void Block_that_only_a_vector_refers_to_is_read_last()
        {
            ReplaceTwoVectors(External * sizeof(float), outdatedIndex: false);

            using (var engine = new LiteEngine(Filename))
            {
                for (var i = 100; i < 106; i++) InsertWithoutIndex(engine, "rows", new BsonDocument { ["_id"] = i, ["text"] = "other" });
            }

            Damage(PageType.Index);

            // 101 and 103 are in the blocks of the deleted vectors
            Read(out _).Where(x => x["text"] == "other").Select(x => x["_id"].AsInt32).Should().Contain(new[] { 101, 103 });
        }

        [Fact]
        public void Compact_document_without_its_schema_is_reported()
        {
            const int trial = 7_000;
            var settings = new ConnectionString { Filename = Filename, CompactStorage = CompactStorageMode.Auto };
            byte[] before = null;

            // The first round finds out how long the compact form is.
            for (var round = 0; round < 2; round++)
            {
                var text = round == 0 ? trial : trial + External * sizeof(float) - CompactLength();
                File.Delete(Filename);

                using (var db = new LiteDatabase(settings))
                {
                    var rows = db.GetCollection("rows");
                    rows.EnsureIndex("v", "$.v", new VectorIndexOptions(External));
                    for (var i = 1; i <= 5; i++) rows.Insert(new BsonDocument { ["_id"] = i, ["v"] = new BsonVector(Values(i, External)) });
                }

                before = File.ReadAllBytes(Filename);

                using (var db = new LiteDatabase(settings))
                {
                    var rows = db.GetCollection("rows");
                    for (var i = 200; i < 204; i++) rows.Insert(Wide(i, 100));
                    for (var i = 200; i < 204; i++) rows.Delete(i);
                    for (var i = 1; i <= 5; i++) rows.Delete(i);
                    for (var i = 100; i < 104; i++) rows.Insert(Wide(i, text));
                }
            }

            CompactLength().Should().Be(External * sizeof(float));
            Restore(before, x => x != PageType.Data && x != PageType.Empty);

            Read(out var errors);

            errors.Should().Contain(x => x.Message.Contains("were left out as vectors, because"));
        }

        [Theory]
        [InlineData((byte)PageType.Index)]
        [InlineData((byte)PageType.VectorIndex)]
        [InlineData((byte)PageType.Collection)]
        public void Failed_read_of_a_page_stops_the_rebuild(byte pageType)
        {
            using (var db = new LiteDatabase(Filename)) Fill(db);

            using var stream = new FailingStream(File.ReadAllBytes(Filename));
            using var log = new MemoryStream();
            using var reader = new FileReaderV8(new EngineSettings { DataStream = stream, LogStream = log }, new System.Collections.Generic.List<FileReaderError>());
            reader.Open();
            stream.FailAt = PagesOf((PageType)pageType).First() * PAGE_SIZE;

            reader.Invoking(x => x.GetDocuments("rows").ToList()).Should().Throw<IOException>().WithMessage("read failed");
        }

        private static BsonDocument Wide(int id, int text)
        {
            var document = new BsonDocument { ["_id"] = id };
            for (var i = 0; i < 9; i++) document["aLongMemberName" + i] = i;
            document["text"] = new string('x', text);
            return document;
        }

        /// <summary>The stored length of the longest compact document in the file.</summary>
        private int CompactLength()
        {
            var bytes = File.ReadAllBytes(Filename);
            return Enumerable.Range(PAGE_SIZE, bytes.Length - PAGE_SIZE - 10)
                .Where(x => BitConverter.ToInt32(bytes, x) == CompactDocumentWriter.Magic)
                .Max(x => BitConverter.ToInt32(bytes, x + 6));
        }

        private sealed class FailingStream : MemoryStream
        {
            public long FailAt = -1;

            public FailingStream(byte[] bytes) : base(bytes) { }

            public override int Read(byte[] buffer, int offset, int count) =>
                this.Position == FailAt ? throw new IOException("read failed") : base.Read(buffer, offset, count);
        }
    }
}
