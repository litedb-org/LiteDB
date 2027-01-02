using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Which documents become compact, compared with a model that really encodes every candidate.
    /// </summary>
    public class CompactPrecheck_Tests
    {
        [Theory]
        [InlineData(11)]
        [InlineData(12)]
        [InlineData(13)]
        [InlineData(14)]
        public void Stored_formats_equal_those_of_encoding_every_candidate(int seed)
        {
            var random = new Random(seed);
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), CompactStorage = CompactStorageMode.Compact });
            var model = new EncodeAlways();
            var shapes = Enumerable.Range(0, 40).Select(_ => Shape(random)).ToArray();
            var expected = new Dictionary<int, bool>();
            var nextId = 1;
            var rejected = 0;

            for (var statement = 0; statement < 250; statement++)
            {
                // One document as in single writes, or enough misses in one statement to start the sampling back-off.
                var size = statement % 25 == 24 ? 60 : random.Next(1, 4);
                var update = expected.Count > 0 && random.Next(3) == 0;
                var documents = Enumerable.Range(0, size).Select(_ => Document(random, shapes[random.Next(shapes.Length)],
                    update ? random.Next(1, nextId) : nextId++)).ToArray();
                if (update) engine.Update("docs", documents).Should().Be(size);
                else engine.Insert("docs", documents, BsonAutoId.Int32).Should().Be(size);

                model.BeginStatement();
                foreach (var document in documents)
                {
                    expected[document["_id"].AsInt32] = model.IsCompact(document);
                    if (model.Rejected) rejected++;
                }
            }

            StoredFormats(engine).Should().Equal(expected.OrderBy(x => x.Key).Select(x => x.Value));
            expected.Values.Count(x => x).Should().BeGreaterThan(50);
            expected.Values.Count(x => !x).Should().BeGreaterThan(50);
            rejected.Should().BeGreaterThan(50, "failed attempts are the case under test");
            model.SmallestAcceptedSaving.Should().Be(9, "the workload has to reach the acceptance limit from both sides");
            model.LargestRejectedSaving.Should().Be(8);
        }

        [Theory]
        [InlineData("abc,def,ghi,jkl")]
        [InlineData("Abc,dEf,ghI,JKL")]
        [InlineData("éb,dÉ,ßh,jü")]
        public void A_shape_first_seen_in_a_hopeless_document_still_counts_as_seen(string names)
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), CompactStorage = CompactStorageMode.Compact });
            var model = new EncodeAlways();
            var expected = new List<bool>();
            for (var id = 1; id <= 4; id++)
            {
                var document = id == 1 ? Hopeless(id, names) : Useful(id, names);
                engine.Insert("docs", new[] { document }, BsonAutoId.Int32);
                model.BeginStatement();
                expected.Add(model.IsCompact(document));
            }
            expected.Should().Equal(false, true, true, true);
            StoredFormats(engine).Should().Equal(expected);
        }

        [Fact]
        public void The_precheck_returns_its_element_array_without_document_data()
        {
            CompactWriteBuffer_Tests.ElementArrayComesBackClean(
                id => new BsonDocument { ["_id"] = id, ["a"] = new string('p', 60) }, compact: false);
        }

        [Fact]
        public void Hopeless_documents_start_the_sampling_back_off()
        {
            const string Names = "abc,def,ghi,jkl";
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), CompactStorage = CompactStorageMode.Compact });
            engine.Insert("docs", new[] { Useful(1, Names), Useful(2, Names) }, BsonAutoId.Int32);

            // One statement: just enough misses, then documents that would all be compact without the back-off.
            var documents = Enumerable.Range(3, CompactSampling.Misses).Select(id => Hopeless(id, Names))
                .Concat(Enumerable.Range(3 + CompactSampling.Misses, CompactSampling.FirstSkip + 5).Select(id => Useful(id, Names)));
            engine.Insert("docs", documents, BsonAutoId.Int32);

            StoredFormats(engine).Should().Equal(new[] { false, true }
                .Concat(Enumerable.Repeat(false, CompactSampling.Misses + CompactSampling.FirstSkip))
                .Concat(Enumerable.Repeat(true, 5)));
        }

        [Fact]
        public void A_hopeless_document_reports_its_shape_only_when_no_stored_schema_matches()
        {
            const string Stored = "abc,def,ghi,jkl", Unknown = "abc,def,ghi,xyz";
            using var file = new TempFile();
            var settings = new EngineSettings { Filename = file.Filename, CompactStorage = CompactStorageMode.Compact };
            using (var engine = new LiteEngine(settings))
            {
                engine.Insert("docs", new[] { Useful(1, Stored), Useful(2, Stored) }, BsonAutoId.Int32);
            }

            // The reopened engine has the schema, but has not seen any shape yet.
            using var reopened = new LiteEngine(settings);
            reopened.Insert("docs", new[] { Hopeless(3, Stored), Hopeless(4, Unknown) }, BsonAutoId.Int32);
            StoredFormats(reopened).Should().Equal(false, true, false, false);

            // Asking from another document says whether the shape was reported before.
            reopened.BeginTrans().Should().BeTrue();
            var snapshot = reopened.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Read, "docs", false);
            snapshot.Schemas.Count.Should().Be(1);
            snapshot.ObserveShape(ShapeHash(Stored)).Should().BeFalse("a stored schema matches it");
            snapshot.ObserveShape(ShapeHash(Unknown)).Should().BeTrue("no stored schema matches it");
            reopened.Rollback();
        }

        // Two documents with the same names: numbers save nothing, Guids save 5 bytes more per field.
        private static BsonDocument Hopeless(int id, string names) => Filled(id, names, () => 1.5m);

        private static BsonDocument Useful(int id, string names) => Filled(id, names, () => Guid.NewGuid());

        private static BsonDocument Filled(int id, string names, Func<BsonValue> value)
        {
            var document = new BsonDocument { ["_id"] = id };
            foreach (var name in names.Split(',')) document[name] = value();
            return document;
        }

        private static ulong ShapeHash(string names)
        {
            var result = 0UL;
            var elements = new[] { "_id" }.Concat(names.Split(',')).Select(name => new KeyValuePair<string, BsonValue>(name, BsonValue.Null)).ToArray();
            new SchemaCatalog().Select(elements, elements.Length, new List<StorageSchema>(), hash =>
            {
                result = hash;
                return false;
            });
            return result;
        }

        private static string[] Shape(Random random)
        {
            // Names differ in their first letter. Upper case and two-byte letters must reach the schema unchanged.
            var count = random.Next(3, 11);
            return Enumerable.Range(0, count).Select(i =>
            {
                var name = "" + (char)('a' + i) + new string(random.Next(4) == 0 ? 'é' : 'n', random.Next(0, 5));
                return random.Next(4) == 0 ? name.ToUpperInvariant() : name;
            }).OrderBy(_ => random.Next()).ToArray();
        }

        private static BsonDocument Document(Random random, string[] shape, int id)
        {
            var document = new BsonDocument();
            var idAt = random.Next(5) == 0 ? shape.Length - 1 : 0;
            for (var i = 0; i < shape.Length; i++)
            {
                if (i == idAt) document["_id"] = id;
                document[shape[i]] = random.Next(20) == 0 ? BsonValue.Null : Value(random);
            }
            return document;
        }

        private static BsonValue Value(Random random)
        {
            switch (random.Next(24))
            {
                case 0: return Guid.NewGuid();
                case 1: case 2: case 3: return new string('é', random.Next(12));
                case 4: return new byte[random.Next(9)];
                case 5: return new BsonVector(new[] { 1f, 2f });
                case 6: return new BsonDocument { ["x"] = 1 };
                case 7: return new BsonArray { 1, "two" };
                case 8: return true;
                case 9: return ObjectId.NewObjectId();
                case 10: return new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                case 11: case 12: return random.NextDouble();
                case 13: return BsonValue.MaxValue;
                case 14: case 15: case 16: return 1.5m;
                default: return (long)random.Next();
            }
        }

        private static bool[] StoredFormats(LiteEngine engine)
        {
            engine.BeginTrans().Should().BeTrue();
            var snapshot = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Read, "docs", false);
            var indexer = new IndexService(snapshot, Collation.Binary, uint.MaxValue);
            var data = new DataService(snapshot, uint.MaxValue);
            var formats = indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending).Select(node =>
            {
                using var reader = new BufferReader(data.Read(node.DataBlock));
                return reader.ReadInt32() == CompactDocumentWriter.Magic;
            }).ToArray();
            engine.Rollback();
            return formats;
        }

        /// <summary>
        /// The storage decision as it was before the precheck: no size estimate, every admitted candidate is encoded.
        /// </summary>
        private sealed class EncodeAlways
        {
            private readonly SchemaCatalog _catalog = new SchemaCatalog();
            private readonly Dictionary<ulong, (int Document, bool Repeated)> _shapes = new Dictionary<ulong, (int Document, bool Repeated)>();
            private CompactSampling _sampling;

            public bool Rejected { get; private set; }
            public int SmallestAcceptedSaving { get; private set; } = int.MaxValue;
            public int LargestRejectedSaving { get; private set; } = int.MinValue;

            public void BeginStatement() => _sampling = new CompactSampling();

            public bool IsCompact(BsonDocument document)
            {
                this.Rejected = false;
                var length = document.GetBytesCount(true);
                if (length < 64) return false;
                var nested = document.Values.Any(x => x.IsDocument || x.IsArray);
                if (!nested && _sampling.Skip()) return false;

                using var encoder = new CompactDocumentWriter(_catalog, shape => this.Observe(shape, document["_id"].GetHashCode()));
                var payload = encoder.Encode(document);
                var saving = payload == null ? int.MinValue : length - payload.Length;
                var useful = saving > 8;
                _sampling.Observe(useful);
                this.Rejected = !useful;
                if (!useful)
                {
                    this.LargestRejectedSaving = Math.Max(this.LargestRejectedSaving, saving);
                    return false;
                }
                this.SmallestAcceptedSaving = Math.Min(this.SmallestAcceptedSaving, saving);
                foreach (var schema in encoder.Pending) _catalog.Add(schema);
                return true;
            }

            private bool Observe(ulong shape, int document)
            {
                if (!_shapes.TryGetValue(shape, out var seen))
                {
                    _shapes.Add(shape, (document, false));
                    return false;
                }
                if (seen.Repeated) return true;
                if (seen.Document == document) return false;
                _shapes[shape] = (document, true);
                return true;
            }
        }
    }
}
