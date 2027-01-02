#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>What the compact cursor and decoder allocate, for valid and for damaged payloads.</summary>
    public class CompactCursorAllocation_Tests
    {
        private struct Skipper : ICompactDocumentConsumer
        {
            public void Read(CompactDocumentReader cursor)
            {
                var fields = cursor.EnterDocument();
                while (fields.MoveNext()) cursor.SkipValue();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Validating_a_whole_document_allocates_nothing(bool withSchema)
        {
            var payload = CompactDecoderParity_Tests.Encode(new BsonDocument
            {
                ["_id"] = 1, ["Text"] = "text", ["Sub"] = new BsonDocument { ["Inner"] = 1L, ["More"] = 2.5m },
                ["Items"] = new BsonArray { 1, "two", new BsonDocument { ["Inner"] = 1, ["Tail"] = BsonValue.Null } }, ["Flag"] = true
            }, withSchema, out var schemas);
            using var stored = new StoredPayload(payload, schemas, payload.Length, true, "Flag");
            void Skip() { var skipper = new Skipper(); stored.Read(ref skipper); }
            for (var i = 0; i < 100; i++) Skip();
            var page = Enumerable.Range(0, 10).Min(_ => ThreadAllocation.Measure(stored.OpenOnly));
            Enumerable.Range(0, 10).Min(_ => ThreadAllocation.Measure(Skip)).Should().Be(page, "only opening the data page may allocate");
        }

        [Fact]
        public void Array_items_are_not_copied()
        {
            var payload = CompactDecoderParity_Tests.Encode(
                new BsonDocument { ["a"] = new BsonArray(Enumerable.Repeat(BsonValue.Null, 1000)) }, false, out var schemas);
            using var stored = new StoredPayload(payload, schemas, payload.Length, true, "a");
            BsonDocument decoded = null;
            for (var i = 0; i < 10; i++) decoded = stored.Decode(null);
            // One list of 1,000 references is 8 KB; a second copy would double it.
            Enumerable.Range(0, 10).Min(_ => ThreadAllocation.Measure(() => decoded = stored.Decode(null))).Should().BeLessThan(12_000);
            var array = decoded["a"].AsArray;
            array.Add(5);
            array.Count.Should().Be(1001);
            stored.Decode(null)["a"].AsArray.Count.Should().Be(1000);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("a")]
        public void Damaged_field_counts_do_not_reserve_much_memory(string selected)
        {
            var payload = PayloadBuilder.FieldClaims(64);
            var fields = selected == null ? null : new HashSet<string> { selected };
            var schemas = new SchemaCatalog();
            LiteException error = null;
            var allocated = ThreadAllocation.Measure(() =>
            {
                try
                {
                    using var reader = new BufferReader(payload);
                    DocumentStorageCodec.Read(reader, fields, () => schemas);
                }
                catch (LiteException ex) { error = ex; }
            });
            (error?.ErrorCode).Should().Be(LiteException.CORRUPT_DOCUMENT);
            // 135 MB before the capacity was capped.
            allocated.Should().BeLessThan(4_000_000);
        }
    }
}
#endif
