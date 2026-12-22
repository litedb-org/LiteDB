#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Reads: allocated bytes per document that compact storage adds to BSON storage of the same
    /// documents. The difference leaves out what planning and test hooks allocate in both databases.
    /// Writes: the codec alone, because index inserts allocate different amounts from run to run.
    /// </summary>
    public class CompactAllocation_Tests
    {
        private const int Rows = 300;
        private readonly ITestOutputHelper _output;

        public CompactAllocation_Tests(ITestOutputHelper output) => _output = output;

        private static BsonDocument Medium(int id)
        {
            var document = new BsonDocument { ["_id"] = id, ["Score"] = id % 100 };
            for (var i = 0; i < 12; i++) document["MediumPropertyName" + i] = i % 3 == 0 ? (BsonValue)("value" + id) : id * i;
            return document;
        }

        private static BsonDocument Heavy(int id) => new BsonDocument
        {
            ["_id"] = id,
            ["Score"] = id % 100,
            ["DescriptionText"] = new string('d', 1200),
            ["LongBodyText"] = new string('b', 1500),
            ["TagValues"] = new BsonArray(Enumerable.Range(0, 12).Select(i => new BsonValue("tag value " + i))),
            ["AttributeMap"] = new BsonDocument(Enumerable.Range(0, 8).ToDictionary(i => "AttributeName" + i, i => (BsonValue)(id + i)))
        };

        private static LiteDatabase Open(CompactStorageMode mode) =>
            new LiteDatabase(new ConnectionString { Filename = ":memory:", CompactStorage = mode });

        // Added bytes per document at commit ed0799232, which copied and fully decoded payloads:
        // medium 3,409 / 3,388 / 3,356 / 458 and heavy 16,505 / 16,707 / 16,447 / 6,119, in the order below.
        [Theory]
        [InlineData("medium", "count", 500)]
        [InlineData("medium", "sort", 500)]
        [InlineData("medium", "projection", 500)]
        [InlineData("medium", "scan", 0)]
        [InlineData("heavy", "count", 500)]
        [InlineData("heavy", "sort", 500)]
        [InlineData("heavy", "projection", 500)]
        [InlineData("heavy", "scan", 500)]
        public void Compact_storage_adds_little_allocation_to_bson_storage(string entity, string operation, int limit)
        {
            Func<int, BsonDocument> create = entity == "medium" ? Medium : Heavy;
            var bson = Measure(CompactStorageMode.Legacy, create, operation);
            var compact = Measure(CompactStorageMode.Compact, create, operation);
            var added = (compact - bson) / Rows;
            _output.WriteLine($"{entity} {operation}: BSON {bson:N0}, compact {compact:N0}, added per document {added:N0}");
            added.Should().BeLessThan(limit);
        }

        private static long Measure(CompactStorageMode mode, Func<int, BsonDocument> create, string operation)
        {
            using var db = Open(mode);
            var docs = db.GetCollection("docs");
            docs.InsertBulk(Enumerable.Range(1, Rows).Select(create));
            var schemas = db.Execute("SELECT COUNT(*) FROM $dump WHERE $.pageType = 'Schema'").Single().AsDocument.Values.Single().AsInt32;
            (schemas > 0).Should().Be(mode == CompactStorageMode.Compact);

            Action Prepare()
            {
                switch (operation)
                {
                    case "count": return () => docs.Count("$.Score = 7").Should().BeGreaterThan(0);
                    case "sort": return () => docs.Query().OrderBy("$.Score").Select("$.Score").Limit(5).ToArray().Should().HaveCount(5);
                    case "projection": return () => docs.Query().Select("$.Score").ToArray().Length.Should().BeGreaterThan(0);
                    default: return () => docs.FindAll().Count().Should().Be(Rows);
                }
            }

            return Least(Prepare());
        }

        /// <summary>The smallest window leaves out occasional growth of shared buffers.</summary>
        private static long Least(Action action)
        {
            for (var warm = 0; warm < 3; warm++) action();
            var least = long.MaxValue;
            for (var window = 0; window < 10; window++) least = Math.Min(least, ThreadAllocation.Measure(action));
            return least;
        }

        // Commit ed0799232, which encoded through a stream and copied the result: medium 2,056 and
        // heavy 17,120 on net8.0, 1,664 and 16,792 on net10.0.
        [Theory]
        [InlineData("medium", 750)]
        [InlineData("heavy", 1000)]
        public void Encoding_and_storing_a_document_allocates_no_payload(string entity, int limit)
        {
            Func<int, BsonDocument> create = entity == "medium" ? Medium : Heavy;
            using var engine = new LiteEngine(new EngineSettings
            {
                DataStream = new MemoryStream(), LogStream = new MemoryStream(), CompactStorage = CompactStorageMode.Compact
            });
            engine.Insert("docs", Enumerable.Range(1, Rows).Select(create), BsonAutoId.Int32);
            engine.BeginTrans().Should().BeTrue();
            var snapshot = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Write, "docs", false);
            snapshot.Schemas.Count.Should().BeGreaterThan(0);

            var document = create(1);
            var page = new byte[8192];
            var length = 0;
            var allocated = Least(() =>
            {
                var plan = DocumentStorageCodec.PrepareWrite(document, snapshot);
                length = plan.EncodedLength;
                using (var writer = new BufferWriter(page)) DocumentStorageCodec.Write(plan, writer);
                ((object)plan as IDisposable)?.Dispose();
            });
            engine.Rollback();

            length.Should().BeLessThan(document.GetBytesCount(true), "the document must be stored compact");
            BitConverter.ToInt32(page, 0).Should().Be(CompactDocumentWriter.Magic);
            _output.WriteLine($"{entity}: {length:N0} encoded bytes, {allocated:N0} allocated");
            allocated.Should().BeLessThan(limit);
        }
    }
}
#endif
