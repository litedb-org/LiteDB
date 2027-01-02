using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>Queries over compact documents read stored bytes like queries over BSON documents.</summary>
    public class CompactBorrowedRead_Tests
    {
        private const string Marker = "UnreadFieldContentUsedAsMarker";

        private static BsonDocument Document(int id) => new BsonDocument
        {
            ["_id"] = id,
            ["CustomerIdentifier"] = id % 10,
            ["CustomerDisplayName"] = "customer é " + id % 7,
            ["CustomerAddress"] = new BsonDocument { ["CityNameField"] = id % 3 == 0 ? "Wien" : "Graz", ["PostalCodeField"] = 1000 + id },
            ["DescriptionText"] = Marker + id + new string('x', id % 5 == 0 ? 20_000 : 200),
            ["RepeatedTagValues"] = new BsonArray(Enumerable.Range(0, 5).Select(i => new BsonValue("tag" + (id + i) % 6)))
        };

        private static ConnectionString Connect(string filename, string password, CompactStorageMode mode) => new ConnectionString
        {
            // A small transaction limit runs a safepoint, which releases pages, between rows.
            Filename = filename, Password = password, CompactStorage = mode, TransactionPageLimit = 8
        };

        private static string[] Run(LiteDatabase db, Func<ILiteCollection<BsonDocument>, IEnumerable<BsonValue>> query, out long materialized)
        {
            BorrowedQueryDiagnostics.Reset();
            var result = query(db.GetCollection("docs")).Select(v => v.ToString()).ToArray();
            materialized = BorrowedQueryDiagnostics.DocumentsMaterialized;
            return result;
        }

        private static readonly (string Name, Func<ILiteCollection<BsonDocument>, IEnumerable<BsonValue>> Query)[] Borrowed =
        {
            ("count", c => new BsonValue[] { c.Count("$.CustomerIdentifier = 3") }),
            ("count nested", c => new BsonValue[] { c.Count("$.CustomerAddress.CityNameField = 'Wien' AND $.CustomerAddress.PostalCodeField > 1050") }),
            ("count string", c => new BsonValue[] { c.Count("$.CustomerDisplayName = 'customer é 2' OR $.Missing > 1") }),
            ("exists", c => new BsonValue[] { c.Exists("$.CustomerIdentifier = 77") }),
            ("projection", c => c.Query().Where("$.CustomerIdentifier < 4").Select("{ a: $.CustomerAddress.PostalCodeField, b: $.CustomerDisplayName }").ToArray())
        };

        [Theory]
        [InlineData(null)]
        [InlineData("password")]
        public void Mixed_compact_and_bson_rows_evaluate_filters_and_projections_without_documents(string password)
        {
            using var file = new TempFile();
            var documents = Enumerable.Range(1, 120).Select(Document).ToArray();
            using (var db = new LiteDatabase(Connect(file.Filename, password, CompactStorageMode.Legacy)))
                db.GetCollection("docs").Insert(documents.Take(60));
            using (var db = new LiteDatabase(Connect(file.Filename, password, CompactStorageMode.Compact)))
            {
                db.GetCollection("docs").Insert(documents.Skip(60));
                for (var id = 1; id <= 120; id += 7) db.GetCollection("docs").Update(documents[id - 1]).Should().BeTrue();
            }

            using var oracle = new LiteDatabase(new ConnectionString { Filename = ":memory:", CompactStorage = CompactStorageMode.Legacy });
            oracle.GetCollection("docs").Insert(documents);
            using (var db = new LiteDatabase(Connect(file.Filename, password, CompactStorageMode.Compact)))
            {
                db.Execute("SELECT COUNT(*) FROM $dump WHERE $.pageType = 'Schema'")
                    .Single().AsDocument.Values.Single().AsInt32.Should().BeGreaterThan(0, "half of the rows must be compact");
                foreach (var (name, query) in Borrowed)
                {
                    var expected = Run(oracle, query, out _);
                    Run(db, query, out var materialized).Should().Equal(expected, name);
                    materialized.Should().Be(0, "{0} must not decode documents", name);
                }
                foreach (var (name, query) in Owning)
                    Run(db, query, out _).Should().Equal(Run(oracle, query, out _), name);
            }
        }

        private static readonly (string Name, Func<ILiteCollection<BsonDocument>, IEnumerable<BsonValue>> Query)[] Owning =
        {
            ("filter", c => c.Find("$.CustomerIdentifier = 3")),
            ("array filter", c => c.Find("$.RepeatedTagValues[*] ANY = 'tag3'")),
            ("sort", c => c.Query().OrderBy("$.CustomerAddress.PostalCodeField", Query.Descending).Limit(10).ToArray()),
            ("group", c => c.Query().GroupBy("$.CustomerIdentifier").Select("{ k: @key, n: COUNT(*) }").ToArray()),
            ("scan", c => c.FindAll())
        };

        [Fact]
        public void Unicode_field_names_need_no_fallback()
        {
            // Borrowed BSON compares raw UTF-8 and gives such documents up; compact names are decoded.
            using var db = new LiteDatabase(new ConnectionString { Filename = ":memory:", CompactStorage = CompactStorageMode.Compact });
            var docs = db.GetCollection("docs");
            docs.Insert(Enumerable.Range(0, 41).Select(id =>
            {
                var document = Document(id);
                document["ÜnicodeFieldName\u212a"] = id % 4;
                document["Kelvin"] = id % 5;
                return document;
            }));
            docs.Delete(0).Should().BeTrue("the first document precedes its schema and may stay BSON");
            BorrowedQueryDiagnostics.Reset();
            docs.Count("$.Kelvin = 2 AND $.CustomerIdentifier >= 0").Should().Be(8);
            BorrowedQueryDiagnostics.DocumentsMaterialized.Should().Be(0);
            docs.Count("$.ÜnicodeFieldName\u212a = 2").Should().Be(10);
        }

        [Fact]
        public void Damage_in_an_unread_field_still_fails_every_query_that_touches_the_document()
        {
            using var file = new TempFile();
            Damage(file, CompactStorageMode.Compact);
            using (var db = new LiteDatabase(Connect(file.Filename, null, CompactStorageMode.Compact)))
            {
                foreach (var (name, query) in Borrowed.Concat(Owning.Where(q => q.Name != "filter" && q.Name != "array filter")))
                {
                    if (name == "exists") continue; // it reads until the first match
                    Action run = () => Run(db, query, out _);
                    var error = run.Should().Throw<LiteException>(name).Which;
                    error.ErrorCode.Should().Be(LiteException.CORRUPT_DOCUMENT, name);
                    error.Message.Should().Contain("collection 'docs'").And.Contain("schema ");
                }
                db.GetCollection("docs").FindById(1)["CustomerIdentifier"].AsInt32.Should().Be(1, "intact documents stay readable");
            }
        }

        [Fact]
        public void A_damaged_header_is_not_reported_with_the_schema_of_an_earlier_row()
        {
            using var file = new TempFile();
            Damage(file, CompactStorageMode.Compact, inHeader: true);
            using var db = new LiteDatabase(Connect(file.Filename, null, CompactStorageMode.Compact));
            // One reader serves all rows of the scan, and the intact rows before this one name a schema.
            Action count = () => db.GetCollection("docs").Count("$.CustomerIdentifier = 3");
            count.Should().Throw<LiteException>().Which.Message.Should()
                .Contain("schema 0,").And.Contain("Invalid compact magic/version/flags.");
        }

        [Fact]
        public void Bson_storage_does_not_notice_the_same_damage_in_an_unread_field()
        {
            // The baseline this codec deliberately stays stricter than: BSON skips text without decoding it.
            using var file = new TempFile();
            Damage(file, CompactStorageMode.Legacy);
            using var db = new LiteDatabase(Connect(file.Filename, null, CompactStorageMode.Legacy));
            db.GetCollection("docs").Count("$.CustomerIdentifier = 3").Should().Be(2);
            Action read = () => db.GetCollection("docs").FindById(13);
            read.Should().Throw<LiteException>("reading the damaged field itself is refused").WithInnerException<DecoderFallbackException>();
        }

        // Break the UTF-8 of one unread string in document 13, or the format version in its compact header,
        // and keep the page checksum valid.
        private static void Damage(TempFile file, CompactStorageMode mode, bool inHeader = false)
        {
            using (var db = new LiteDatabase(Connect(file.Filename, null, mode)))
                db.GetCollection("docs").Insert(Enumerable.Range(1, 20).Select(Document));
            var bytes = File.ReadAllBytes(file.Filename);
            var marker = Encoding.UTF8.GetBytes(Marker + "13");
            var position = Enumerable.Range(0, bytes.Length - marker.Length)
                .Single(i => bytes[i] == marker[0] && bytes.Skip(i).Take(marker.Length).SequenceEqual(marker));
            var damaged = position + 3;
            if (inHeader)
            {
                while (BitConverter.ToInt32(bytes, position) != CompactDocumentWriter.Magic) position--;
                damaged = position + 4; // the version follows the four magic bytes
            }
            bytes[damaged] = 0xFF;
            PageChecksum.Write(new BufferSlice(bytes, position / Constants.PAGE_SIZE * Constants.PAGE_SIZE, Constants.PAGE_SIZE));
            File.WriteAllBytes(file.Filename, bytes);
        }
    }
}
