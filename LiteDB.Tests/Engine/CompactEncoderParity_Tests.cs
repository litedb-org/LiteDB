using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The stored bytes of compact documents are a file format. Every generated document must encode to
    /// the bytes, the schemas and the BSON fallbacks of <see cref="CompactCodecOracle"/>.
    /// </summary>
    public class CompactEncoderParity_Tests
    {
        private static BsonDocument Doc(params (string Name, BsonValue Value)[] fields)
        {
            var doc = new BsonDocument();
            foreach (var field in fields) doc[field.Name] = field.Value;
            return doc;
        }

        private static BsonDocument Wide(int fields, string prefix, int nameLength = 0) =>
            Doc(Enumerable.Range(0, fields).Select(i => ((prefix + i).PadRight(nameLength, 'n'), (BsonValue)i)).ToArray());

        private static BsonDocument Nested(int depth)
        {
            var doc = Doc(("Leaf", 1));
            for (var i = 0; i < depth; i++) doc = Doc(("Level", doc));
            return doc;
        }

        /// <summary>Unusual names, sizes and shapes; every one is encoded repeatedly so schemas are admitted.</summary>
        internal static IEnumerable<BsonDocument> Edges()
        {
            yield return new BsonDocument();
            yield return Doc(("_id", 1));
            yield return Doc(("a", 1), ("_id", 2), ("b", 3));
            yield return Doc(("a", 1), ("_ID", 2), ("b", 3));
            yield return Doc(("_id", new BsonDocument { ["key"] = 1 }), ("a", 1));
            yield return Doc(("a", new BsonDocument { ["x"] = 1, ["_Id"] = 2 }));
            yield return Doc(("", 1), (" ", 2), ("a.b", 3), ("$ref", 4), ("[0]", 5), ("\"quoted\"", 6));
            yield return Doc(("nul\0name", 1), ("a", 2));
            yield return Doc(("outer", Doc(("nul\0name", 1))));
            yield return Doc(("lone\ud800name", 1), ("a", 2));
            yield return Doc(("a", "lone\udc00value"), ("b", 2));
            yield return Doc(("a", Doc(("b", 1))), ("c", new BsonArray { "ok", "lone\ud800" }));
            yield return Doc(("İı\u212aſ", 1), ("ǅ", 2), ("😀", 3), ("e\u0301", 4), ("\u00e9", 5));
            yield return Doc(("Casing", 1), ("other", 2));
            yield return Doc(("CASING", 1), ("OTHER", 2));
            yield return Doc((new string('n', 512), 1));
            yield return Doc((new string('n', 513), 1));
            yield return Doc((new string('n', ushort.MaxValue), 1));
            yield return Doc((new string('n', ushort.MaxValue + 1), 1));
            yield return Wide(127, "f");
            yield return Wide(128, "f");
            yield return Wide(129, "f");
            yield return Wide(10, "definition-too-long", 480);
            yield return Wide(ushort.MaxValue, "x");
            yield return Wide(ushort.MaxValue + 1, "x");
            foreach (var depth in new[] { 1, 31, 62, 63, 64, 65 }) yield return Nested(depth);
            yield return Doc(("text", new string('x', 100_000)), ("tail", "é"));
            yield return Doc(("text", string.Concat(Enumerable.Repeat("世界😀é", 20_000))));
            yield return Doc(("bytes", new byte[1_000_000]), ("tail", 1));
            yield return Doc(("vector", new BsonVector(new float[0])), ("other", new BsonVector(new float[ushort.MaxValue])));
            yield return Doc(("vector", new BsonVector(new float[ushort.MaxValue + 1])));
            yield return Doc(("array", new BsonArray(Enumerable.Range(0, 5000).Select(i => new BsonValue(i)))));
            // Subsets, reorderings and additions of one shape: schema reuse and evolution.
            yield return Doc(("Alpha", 1), ("Beta", 2), ("Gamma", 3));
            yield return Doc(("Alpha", 1), ("Gamma", 3));
            yield return Doc(("Beta", BsonValue.Null));
            yield return Doc(("Gamma", 3), ("Alpha", 1));
            yield return Doc(("Alpha", 1), ("Beta", 2), ("Gamma", 3), ("Delta", 4));
        }

        // DiskService.ObserveShape: a shape is admitted by the second distinct document that has it.
        private sealed class Admission
        {
            private readonly Dictionary<ulong, (int Document, bool Repeated)> _shapes = new Dictionary<ulong, (int, bool)>();
            internal readonly List<ulong> Observed = new List<ulong>();
            internal int Document;

            internal bool Observe(ulong shape)
            {
                Observed.Add(shape);
                if (!_shapes.TryGetValue(shape, out var seen)) { _shapes.Add(shape, (Document, false)); return false; }
                if (seen.Repeated) return true;
                if (seen.Document == Document) return false;
                _shapes[shape] = (Document, true);
                return true;
            }
        }

        private static string Outcome(Func<byte[]> encode, out byte[] bytes)
        {
            bytes = null;
            try { bytes = encode(); return bytes == null ? "bson" : "compact"; }
            catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Encoder_writes_the_same_bytes_schemas_and_fallbacks_as_the_oracle(bool engineAdmission)
        {
            var random = new Random(20261222);
            var documents = CompactStorageDifferential_Tests.Generate(3184, 900)
                .Concat(Edges().SelectMany(doc => new[] { doc, doc, doc }))
                .Concat(Edges().OrderBy(_ => random.Next()))
                .Concat(Enumerable.Range(0, 600).Select(i => Wide(2, "churn" + i / 2 + "-"))) // exhausts the 256 schemas
                .Concat(CompactStorageDifferential_Tests.Generate(7, 200, firstId: 900))
                .ToArray();
            var catalog = new SchemaCatalog();
            var oracleCatalog = new CompactCodecOracle.Catalog();
            var admission = new Admission();
            var oracleAdmission = new Admission();
            var outcomes = new Dictionary<string, int>();

            for (var i = 0; i < documents.Length; i++)
            {
                admission.Document = oracleAdmission.Document = i;
                List<StorageSchema> expectedPending = null, pending;
                var expectedOutcome = Outcome(() => CompactCodecOracle.Encode(documents[i], oracleCatalog,
                    engineAdmission ? oracleAdmission.Observe : (Func<ulong, bool>)null, out expectedPending), out var expected);
                // A document over a limit of the compact form is stored as BSON, without an exception.
                if (expectedOutcome.StartsWith("NotSupportedException: Compact ")) expectedOutcome = "bson";
                if (expectedOutcome.EndsWith("Vector length must fit into UInt16")) expectedOutcome = "LiteException: Vector has 65536 values, but a stored vector can have at most 65535.";
                string outcome;
                byte[] actual;
                using (var writer = new CompactDocumentWriter(catalog, engineAdmission ? admission.Observe : (Func<ulong, bool>)null, 1))
                {
                    pending = writer.Pending;
                    outcome = Outcome(() => writer.Encode(documents[i]), out actual);
                }

                outcome.Should().Be(expectedOutcome, "document {0}", i);
                if (expected != null) actual.AsSpan().SequenceEqual(expected).Should().BeTrue("document {0} must keep its stored bytes", i);
                admission.Observed.Should().Equal(oracleAdmission.Observed, "document {0} must observe the same shapes", i);
                admission.Observed.Clear();
                oracleAdmission.Observed.Clear();

                // The engine persists tentative schemas only with a compact document.
                if (expected == null) continue;
                pending.SelectPlain(s => (s.Id, s.Fingerprint, Convert.ToBase64String(s.Definition)))
                    .Should().Equal(expectedPending.SelectPlain(s => (s.Id, s.Fingerprint, Convert.ToBase64String(s.Definition))));
                foreach (var schema in pending) catalog.Add(schema);
                oracleCatalog.Schemas.AddRange(expectedPending);
                outcome += expectedPending.Count > 0 ? "+schema" : expected[10] == 0 ? "+inline" : "+reuse";
                outcomes[outcome] = outcomes.TryGetValue(outcome, out var count) ? count + 1 : 1;
            }

            outcomes.Keys.Should().Contain(new[] { "compact+schema", "compact+inline", "compact+reuse" });
            catalog.Count.Should().Be(StorageSchema.MaxSchemas, "the run must also cover a full catalog");
        }

        [Fact]
        public void Stored_bytes_match_a_recorded_payload()
        {
            var catalog = new SchemaCatalog();
            var document = Doc(("_id", 7), ("Name", "é"), ("Amount", -1.50m), ("Tags", new BsonArray { true, 2L }), ("Sub", Doc(("X", 0.5))));
            CompactCodec_Tests.Encode(document, catalog);
            var payload = CompactCodec_Tests.Encode(document, catalog);
            BitConverter.ToString(payload).Replace("-", "").Should().Be(RecordedPayload,
                "this payload was written by commit ed0799232 and is stored in existing files");
        }

        // Header, schema 1 with fingerprint and bitmap, then the values in order.
        internal const string RecordedPayload = 
            "42444CC101005B00000001000000F87B4F4D53F118211F02070000000602000000C3A905960000000000000000000000000002" +
            "8008020000000C010302000000000000000702000000EFF7C4ACAE2FB7E00104000000000000E03F";
    }
}
