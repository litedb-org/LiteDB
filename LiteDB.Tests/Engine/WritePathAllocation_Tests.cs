#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Allocated bytes of the per-document write overhead. Limits lie between the measured cost and the cost
    /// of the iterators, closures and failed encodings that writes used before.
    /// </summary>
    public class WritePathAllocation_Tests
    {
        private const int Repeat = 200;
        private readonly ITestOutputHelper _output;

        public WritePathAllocation_Tests(ITestOutputHelper output) => _output = output;

        [Fact]
        public void Writing_the_fields_of_a_document_allocates_nothing()
        {
            var document = new BsonDocument
            {
                ["Key"] = 1, ["_id"] = 2, ["Text"] = "payload", ["Sub"] = new BsonDocument { ["_id"] = 1, ["When"] = DateTime.UtcNow },
                ["List"] = new BsonArray { 1, new BsonDocument { ["a"] = 1L, ["b"] = 2.5 } }
            };
            var length = document.GetBytesCount(true);
            using var writer = new BufferWriter(new BufferSlice(new byte[length * (Repeat + 1) + 1], 0, length * (Repeat + 1) + 1));
            writer.WriteDocument(document, false);

            ThreadAllocation.Measure(() =>
            {
                for (var i = 0; i < Repeat; i++) writer.WriteDocument(document, false);
            }).Should().BeLessThan(Repeat * 16);
        }

        [Fact]
        public void Visiting_the_indexes_of_a_collection_allocates_nothing()
        {
            using var engine = Open(CompactStorageMode.Legacy);
            engine.Insert("docs", new[] { Small(1) }, BsonAutoId.Int32);
            engine.EnsureIndex("docs", "Key", "$.Key", false);
            engine.BeginTrans().Should().BeTrue();
            var page = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Read, "docs", false).CollectionPage;
            var seen = 0;
            void Visit()
            {
                foreach (var index in page.GetCollectionIndexes()) seen += index.IndexType == 0 ? 1 : 1000;
                foreach (var _ in page.GetVectorIndexes()) seen += 1000;
            }
            Visit();

            ThreadAllocation.Measure(() =>
            {
                for (var i = 0; i < Repeat; i++) Visit();
            }).Should().BeLessThan(Repeat * 16);
            seen.Should().Be(2 * (Repeat + 1));
            engine.Rollback();
        }

        [Fact]
        public void A_started_sequence_allocates_only_the_id()
        {
            using var engine = Open(CompactStorageMode.Legacy);
            engine.BeginTrans().Should().BeTrue();
            var snapshot = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Write, "docs", true);
            var next = WritePathSequence_Tests.Method<Func<Snapshot, BsonAutoId, BsonValue>>(engine, "GetSequence");
            var set = WritePathSequence_Tests.Method<Action<Snapshot, BsonValue>>(engine, "SetSequence");
            var ids = Enumerable.Range(1, Repeat).Select(id => new BsonValue(id * 10)).ToArray();
            next(snapshot, BsonAutoId.Int32);
            set(snapshot, 5);

            // A 32-bit process cannot write a long atomically, so there the dictionary itself replaces its
            // node on every update. Leave that out by measuring the same updates on a plain dictionary.
            var plain = new ConcurrentDictionary<string, long>();
            plain["docs"] = 0;
            var dictionary = ThreadAllocation.Measure(() =>
            {
                for (var i = 0; i < Repeat; i++) plain.TryUpdate("docs", i + 1, i);
            });
            plain["docs"].Should().Be(Repeat);

            (ThreadAllocation.Measure(() =>
            {
                foreach (var id in ids) set(snapshot, id);
            }) - dictionary).Should().BeLessThan(Repeat * 16);

            // A BsonValue and its boxed number.
            (ThreadAllocation.Measure(() =>
            {
                for (var i = 0; i < Repeat; i++) next(snapshot, BsonAutoId.Int64);
            }) - dictionary).Should().BeLessThan(Repeat * 96);
            engine.Rollback();
        }

        [Fact]
        public void Single_value_keys_are_evaluated_without_an_iterator_and_a_hash_set()
        {
            // The same update with the same nodes, once with single-value and once with multi-value indexes.
            // Each document has one key per index either way, so only the key evaluation differs.
            const int Indexes = 32;
            long PerKey(string path)
            {
                using var engine = Open(CompactStorageMode.Legacy);
                var document = Small(1);
                engine.Insert("docs", new[] { document }, BsonAutoId.Int32);
                for (var i = 0; i < Indexes; i++) engine.EnsureIndex("docs", "i" + i, path, false);
                engine.BeginTrans().Should().BeTrue();
                engine.Update("docs", new[] { document }).Should().Be(1);
                var documents = new[] { document };
                var bytes = ThreadAllocation.Measure(() =>
                {
                    for (var i = 0; i < Repeat; i++) engine.Update("docs", documents);
                });
                engine.Rollback();
                return bytes / Repeat / Indexes;
            }

            var single = PerKey("$.Key");
            var multiple = PerKey("ITEMS($.Key)");
            _output.WriteLine($"index key: {single} B with a single value, {multiple} B with an iterator and a set");
            (multiple - single).Should().BeGreaterThan(300, $"single {single}, multiple {multiple} bytes per key");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_small_single_write_does_not_pay_for_a_compact_attempt_that_cannot_succeed(bool vector)
        {
            // Below CompactSampling.Misses: a longer run in one transaction stops trying anyway.
            const int Attempts = 12;
            using var engine = Open(CompactStorageMode.Compact);
            // Two documents of one shape: from here on every real attempt builds a schema and encodes.
            BsonDocument Row(int id)
            {
                var row = Small(id);
                if (vector) row["Payload"] = new BsonVector(new float[10]);
                return row;
            }
            engine.Insert("docs", new[] { Row(1), Row(2) }, BsonAutoId.Int32);
            engine.BeginTrans().Should().BeTrue();
            var document = Row(3);
            var transaction = engine.GetMonitor().GetThreadTransaction();
            var snapshot = transaction.CreateSnapshot(LockMode.Write, "docs", false);
            DocumentStorageCodec.PrepareWrite(document, snapshot).EncodedLength.Should().Be(document.GetBytesCount(true), "it is stored as BSON");

            var bytes = ThreadAllocation.Measure(() =>
            {
                for (var i = 0; i < Attempts; i++) DocumentStorageCodec.PrepareWrite(document, snapshot);
            }) / Attempts;
            bytes.Should().BeLessThan(500);
            engine.Rollback();
        }

        private static LiteEngine Open(CompactStorageMode mode) =>
            new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), CompactStorage = mode });

        private static BsonDocument Small(int id) => new BsonDocument { ["_id"] = id, ["Key"] = 5, ["Value"] = 7, ["Payload"] = new string('p', 40) };
    }
}
#endif
