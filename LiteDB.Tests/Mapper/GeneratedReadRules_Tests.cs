using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>Rules of direct reads whose violation gives plausible results: lost fields, kept pages, stale values.</summary>
    public class GeneratedReadRules_Tests
    {
        [Theory]
        [InlineData(CompactStorageMode.Legacy)]
        [InlineData(CompactStorageMode.Compact)]
        public void Into_copies_whole_documents_and_not_mapped_rows(CompactStorageMode mode)
        {
            // Such a query returns the number of copies, which no entity can be created from: both paths fail alike.
            (string Failure, BsonDocument[] Copies) Copy(bool direct)
            {
                using var db = GeneratedRead_Tests.Open(mode, direct);
                var records = db.GetGeneratedCollection<ReadRecord>("records");
                records.Insert(Enumerable.Range(1, 20).Select(ReadRecord.Create));
                db.GetCollection("records").Insert(new BsonDocument { ["_id"] = 21, ["NotInTheEntity"] = "kept" });
                var failure = Record.Exception(() => records.Find(new Query { Into = "copy" }).ToList());
                var copies = db.GetCollection("copy").FindAll().OrderBy(d => d["_id"].AsInt32).ToArray();
                copies.Should().Equal(db.GetCollection("records").FindAll().OrderBy(d => d["_id"].AsInt32));
                return (failure?.GetType().Name, copies);
            }

            var expected = Copy(direct: false);
            var actual = Copy(direct: true);
            actual.Failure.Should().Be(expected.Failure);
            actual.Copies.Should().HaveCount(21).And.Equal(expected.Copies);
        }

        [Fact]
        public void A_scan_releases_the_pages_of_rows_it_has_returned()
        {
            const int limit = 20;
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, TransactionPageLimit = limit }, ReadRecord.Mapper(true));
            var records = db.GetGeneratedCollection<ReadRecord>("records");
            records.Insert(Enumerable.Range(1, 300).Select(id =>
            {
                var record = ReadRecord.Create(id);
                record.Codes = new[] { new string('x', 6000) }; // about one page each
                return record;
            }));
            db.Checkpoint();

            var most = 0;
            foreach (var _ in records.FindAll())
                foreach (var transaction in db.GetCollection("$transactions").FindAll())
                    most = Math.Max(most, transaction["transactionSize"].AsInt32);

            most.Should().BeInRange(1, limit * 3, "the scan reads more than 300 pages");
        }

        [Fact]
        public void A_repeated_BSON_name_replaces_the_earlier_value_whatever_the_types()
        {
            foreach (var first in GeneratedRead_Tests.StoredValues())
            {
                foreach (var second in GeneratedRead_Tests.StoredValues())
                {
                    var payload = Repeat(first, second);
                    using var stored = new StoredPayload(payload, new StorageSchema[0], payload.Length, true);
                    var expected = stored.Decode(null)["a"];
                    var values = new MappedValues(new MappedFields(new[] { "a" }));
                    stored.ReadMapped(values);
                    var actual = values.ToBson(values[0]);
                    actual.Type.Should().Be(expected.Type, "{0} then {1}", first.Type, second.Type);
                    JsonSerializer.Serialize(actual).Should().Be(JsonSerializer.Serialize(expected), "{0} then {1}", first.Type, second.Type);
                }
            }
        }

        // { a: first, A: second }
        private static byte[] Repeat(BsonValue first, BsonValue second)
        {
            IEnumerable<byte> Element(string name, BsonValue value)
            {
                var document = BsonSerializer.Serialize(new BsonDocument { [name] = value });
                return document.Skip(4).Take(document.Length - 5);
            }

            var elements = Element("a", first).Concat(Element("A", second)).ToArray();
            return BitConverter.GetBytes(elements.Length + 5).Concat(elements).Concat(new byte[] { 0 }).ToArray();
        }
    }
}
