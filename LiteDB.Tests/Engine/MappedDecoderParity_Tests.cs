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
    /// Reading only the fields of a generated entity must give the values the whole document has for them, and must
    /// refuse exactly the payloads that decoding the whole document refuses, with the same exception, even when the
    /// damage is in a field the entity does not have.
    /// </summary>
    public class MappedDecoderParity_Tests
    {
        private static readonly string[] All =
        {
            "_id", "Text", "Sub", "Items", "Flag", "When", "Money", "Real", "Key", "Oid", "Blob", "Vec", "Big", "Nothing", "Low", "High"
        };

        // Stored order, another order, another case, few fields, no fields, and names the document does not have.
        private static readonly string[][] FieldSets =
        {
            All, Enumerable.Reverse(All).ToArray(), All.Select(name => name.ToUpperInvariant()).ToArray(),
            new[] { "Flag" }, new string[0], new[] { "Missing", "Text", "Té", "a\0b", "" }
        };

        public enum Format { Bson, Inline, Schema }

        private static byte[] Encode(BsonDocument document, Format format, out List<StorageSchema> schemas)
        {
            schemas = new List<StorageSchema>();
            return format == Format.Bson ? BsonSerializer.Serialize(document)
                : CompactDecoderParity_Tests.Encode(document, format == Format.Schema, out schemas);
        }

        /// <summary>The values as a document, or the exception as text.</summary>
        private static (BsonDocument Document, string Error) Outcome(Func<BsonDocument> read)
        {
            try { return (read(), null); }
            catch (Exception ex)
            {
                return (null, ex.GetType().Name + "/" + (ex as LiteException)?.ErrorCode + "/" + ex.InnerException?.GetType().Name + "/" + ex.Message);
            }
        }

        private static BsonDocument ReadMapped(StoredPayload stored, MappedValues values, string[] names)
        {
            stored.ReadMapped(values);
            var document = new BsonDocument();
            for (var i = 0; i < names.Length; i++)
                if (values[i].IsPresent) document[names[i]] = values.ToBson(values[i]);
            return document;
        }

        /// <summary>Compare one stored payload; true when it can be read.</summary>
        private static bool Compare(StoredPayload stored, MappedValues values, string[] names, string because)
        {
            var (whole, wholeError) = Outcome(() => stored.Decode(null));
            var (mapped, mappedError) = Outcome(() => ReadMapped(stored, values, names));

            mappedError.Should().Be(wholeError, because);
            if (whole == null) return false;

            var expected = new BsonDocument();
            foreach (var name in names) if (whole.TryGetValue(name, out var value)) expected[name] = value;
            var differences = new List<string>();
            CompactStorageDifferential_Tests.Compare(expected, mapped, "$", differences);
            differences.Should().BeEmpty(because);
            return true;
        }

        /// <summary>Released versions stored arrays of any depth: the stack must not decide whether the process survives.</summary>
        [Fact]
        public void Deep_arrays_are_read_or_refused_without_overflowing_the_stack()
        {
            var names = new[] { "x", "after" };
            (BsonDocument Document, Exception Error) Read(int depth, int stack)
            {
                using var stored = new StoredPayload(LiteDB.Tests.Document.DeepNesting_Tests.Encode(depth, array: true), new StorageSchema[0], DataService.MAX_DATA_BYTES_PER_PAGE, true);
                BsonDocument document = null;
                Exception error = null;
                var thread = new System.Threading.Thread(() => error = Record.Exception(() => document = ReadMapped(stored, new MappedValues(new MappedFields(names)), names)), stack);
                thread.Start();
                thread.Join();
                return (document, error);
            }

            var (read, none) = Read(500, 1024 * 1024);
            none.Should().BeNull();
            read["after"].AsInt32.Should().Be(7);
            var levels = 0;
            for (var value = read["x"]; value.IsArray && value.AsArray.Count > 0; value = value.AsArray[0]) levels++;
            levels.Should().Be(499);

            var (_, refused) = Read(100_000, 512 * 1024);
            refused.Should().BeOfType<LiteException>().Which.StackExhausted.Should().BeTrue();
        }

        [Theory]
        [InlineData(Format.Bson, false)]
        [InlineData(Format.Bson, true)]
        [InlineData(Format.Inline, false)]
        [InlineData(Format.Inline, true)]
        [InlineData(Format.Schema, false)]
        [InlineData(Format.Schema, true)]
        public void Every_block_split_reads_the_values_of_the_document(Format format, bool utcDate)
        {
            var payload = Encode(CompactDecoderParity_Tests.Sample(), format, out var schemas);
            foreach (var blockSize in Enumerable.Range(1, 24).Concat(new[] { payload.Length - 1, payload.Length }))
            {
                using var stored = new StoredPayload(payload, schemas, blockSize, utcDate);
                foreach (var names in FieldSets)
                {
                    // The second read has the name cache and the reused values of the first.
                    var values = new MappedValues(new MappedFields(names));
                    for (var read = 0; read < 2; read++)
                        Compare(stored, values, names, $"block size {blockSize}, {names.Length} fields, read {read}").Should().BeTrue();
                }
            }
        }

        [Fact]
        public void Generated_documents_read_the_values_of_the_document()
        {
            var catalog = new SchemaCatalog();
            var random = new Random(41);
            int bson = 0, compact = 0;
            foreach (var document in CompactStorageDifferential_Tests.Generate(3021, 150).Concat(CompactEncoderParity_Tests.Edges()))
            {
                foreach (var asBson in new[] { true, false })
                {
                    byte[] payload;
                    try { payload = asBson ? BsonSerializer.Serialize(document) : CompactCodec_Tests.Encode(document, catalog); }
                    catch (Exception ex) when (ex is NotSupportedException || ex is ArgumentException || ex is LiteException) { continue; }
                    if (payload == null) continue; // stored as BSON
                    var names = document.Keys.Where(_ => random.Next(4) != 0).OrderBy(_ => random.Next()).Concat(new[] { "no such field" }).ToArray();
                    var values = new MappedValues(new MappedFields(names));
                    foreach (var size in new[] { DataService.MAX_DATA_BYTES_PER_PAGE, Math.Min(DataService.MAX_DATA_BYTES_PER_PAGE, Math.Max(payload.Length / 60, 1 + random.Next(200))) })
                    {
                        using var stored = new StoredPayload(payload, catalog.Schemas, size, random.Next(2) == 0);
                        Compare(stored, values, names, $"document {bson + compact}, block size {size}").Should().BeTrue();
                    }
                    if (asBson) bson++; else compact++;
                }
            }
            bson.Should().BeGreaterThan(150);
            compact.Should().BeGreaterThan(150);
        }

        [Theory]
        [InlineData(Format.Bson, 0)]
        [InlineData(Format.Bson, 7)]
        [InlineData(Format.Inline, 0)]
        [InlineData(Format.Inline, 7)]
        [InlineData(Format.Schema, 0)]
        [InlineData(Format.Schema, 7)]
        public void Damage_at_every_byte_is_judged_like_the_document(Format format, int blockSize)
        {
            var payload = Encode(CompactDecoderParity_Tests.Sample(), format, out var schemas);
            using var stored = new StoredPayload(payload, schemas, blockSize == 0 ? payload.Length : blockSize, true);
            var sets = new[] { All, new[] { "Flag" } }.Select(names => (Names: names, Values: new MappedValues(new MappedFields(names)))).ToArray();
            int refused = 0, accepted = 0;

            for (var position = 0; position < payload.Length; position++)
            {
                foreach (var damage in new Func<byte, byte>[] { b => (byte)(b ^ 1), b => (byte)(b ^ 0x20), b => (byte)(b ^ 0x80), b => 0, b => 0xFF })
                {
                    var damaged = (byte[])payload.Clone();
                    damaged[position] = damage(payload[position]);
                    stored.Store(damaged);
                    foreach (var (names, values) in sets)
                    {
                        if (Compare(stored, values, names, $"byte {position} = {damaged[position]:X2}, {names.Length} fields")) accepted++;
                        else refused++;
                    }
                }
            }
            refused.Should().BeGreaterThan(200);
            accepted.Should().BeGreaterThan(200);
        }

        [Theory]
        [InlineData(Format.Bson)]
        [InlineData(Format.Inline)]
        [InlineData(Format.Schema)]
        public void Every_truncation_is_refused_like_the_document(Format format)
        {
            var payload = Encode(CompactDecoderParity_Tests.Sample(), format, out var schemas);
            var values = new MappedValues(new MappedFields(All));
            var none = new MappedValues(new MappedFields(new[] { "Missing" }));
            for (var length = 4; length < payload.Length; length++)
            {
                foreach (var blockSize in new[] { 64, 5000 })
                {
                    using var stored = new StoredPayload(payload.Take(length).ToArray(), schemas, blockSize, true);
                    Compare(stored, values, All, $"{length} bytes, block size {blockSize}").Should().BeFalse();
                    Compare(stored, none, new[] { "Missing" }, $"{length} unmapped bytes, block size {blockSize}").Should().BeFalse();
                }
            }
        }

        [Theory]
        [MemberData(nameof(CompactDecoderParity_Tests.Malformed), MemberType = typeof(CompactDecoderParity_Tests))]
        public void Malformed_compact_field_is_judged_like_the_document(string name, byte[] payload) =>
            JudgeSkippedField(name, payload);

        public static IEnumerable<object[]> MalformedBson()
        {
            byte[] Text(params byte[] bytes) => BitConverter.GetBytes(bytes.Length + 1).Concat(bytes).Concat(new byte[] { 0 }).ToArray();
            byte[] Container(params byte[] elements) => BitConverter.GetBytes(elements.Length + 5).Concat(elements).Concat(new byte[] { 0 }).ToArray();
            object[] Case(string name, byte type, params byte[] value) => new object[] { name, Bson(type, value) };

            yield return Case("control", 0x10, 1, 0, 0, 0);
            yield return Case("unknown type", 0x42);
            yield return Case("type zero", 0x00);
            yield return Case("boolean 2", 0x08, 2);
            yield return Case("invalid UTF-8", 0x02, Text(0xC3, 0x28));
            yield return Case("text with nul", 0x02, Text((byte)'a', 0, (byte)'b'));
            yield return Case("text without terminator", 0x02, 2, 0, 0, 0, (byte)'a', 7);
            yield return Case("zero text length", 0x02, 0, 0, 0, 0);
            yield return Case("huge text length", 0x02, 255, 255, 255, 127);
            yield return Case("text beyond the document", 0x02, 200, 0, 0, 0, 0);
            yield return Case("binary subtype", 0x05, 1, 0, 0, 0, 9, 1);
            yield return Case("short guid", 0x05, 3, 0, 0, 0, 4, 1, 2, 3);
            yield return Case("binary beyond the document", 0x05, 200, 0, 0, 0, 0, 1);
            yield return Case("decimal flags", 0x13, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0);
            yield return Case("date beyond the range", 0x09, 255, 255, 255, 255, 255, 255, 255, 127);
            yield return Case("vector beyond the document", 0x64, 255, 255, 1);
            yield return Case("array", 0x04, Container(0x10, (byte)'0', 0, 1, 0, 0, 0));
            yield return Case("array with a repeated name", 0x04, Container(0x0A, (byte)'0', 0, 0x0A, (byte)'0', 0));
            yield return Case("array with an invalid name", 0x04, Container(0x0A, 0xFF, 0));
            yield return Case("array with a non-ASCII name", 0x04, Container(0x0A, 0xC3, 0xA9, 0));
            yield return Case("array item beyond the array", 0x04, Container(0x12, (byte)'0', 0, 1));
            yield return Case("array without terminator", 0x04, 6, 0, 0, 0, 1, 1);
            yield return Case("array text beyond the array", 0x04, Container(new byte[] { 0x02, (byte)'0', 0 }.Concat(new byte[] { 9, 0, 0, 0, 0 }).ToArray()));
            yield return Case("document with an invalid name", 0x03, Container(0x0A, 0xFF, 0));
            yield return Case("document with an invalid text", 0x03, Container(new byte[] { 0x02, (byte)'a', 0 }.Concat(Text(0xC3, 0x28)).ToArray()));
            yield return Case("document of length 4", 0x03, 4, 0, 0, 0, 0);
            foreach (var depth in new[] { 200, 254, 255, 256, 257 })
            {
                var nested = new byte[] { 5, 0, 0, 0, 0 };
                for (var i = 1; i < depth; i++) nested = Container(new byte[] { 0x04, (byte)'0', 0 }.Concat(nested).ToArray());
                yield return Case("arrays nested " + depth, 0x04, nested);
            }
            yield return new object[] { "duplicate name", Bson(0x0A, new byte[0], "WANTED") };
            yield return new object[] { "empty name", Bson(0x0A, new byte[0], "") };
        }

        /// <summary>A document with _id, one field of raw bytes, then Wanted = 2.</summary>
        private static byte[] Bson(byte type, byte[] value, string name = "Skipped")
        {
            var tail = BsonSerializer.Serialize(new BsonDocument { ["_id"] = 1, ["Wanted"] = 2 });
            var idLength = 1 + 4 + 4;
            var bytes = tail.Take(4 + idLength).Concat(new[] { type }).Concat(name.Select(c => (byte)c)).Concat(new byte[] { 0 })
                .Concat(value).Concat(tail.Skip(4 + idLength)).ToArray();
            BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 0);
            return bytes;
        }

        [Theory]
        [MemberData(nameof(MalformedBson))]
        public void Malformed_bson_field_is_judged_like_the_document(string name, byte[] payload) =>
            JudgeSkippedField(name, payload);

        private static void JudgeSkippedField(string name, byte[] payload)
        {
            foreach (var blockSize in new[] { Math.Min(payload.Length, DataService.MAX_DATA_BYTES_PER_PAGE), 3 })
            {
                using var stored = new StoredPayload(payload, new StorageSchema[0], blockSize, true);
                foreach (var names in new[] { new[] { "_id", "Skipped", "Wanted" }, new[] { "Wanted" } })
                {
                    var values = new MappedValues(new MappedFields(names));
                    for (var read = 0; read < 2; read++)
                    {
                        var readable = Compare(stored, values, names, $"{name}, block size {blockSize}, {names.Length} fields");
                        if (name == "control") readable.Should().BeTrue();
                    }
                }
            }
        }

        [Fact]
        public void Repeated_bson_name_keeps_the_last_value_also_when_it_is_null_or_an_array()
        {
            var payload = Bson(0x04, new byte[] { 12, 0, 0, 0, 0x10, (byte)'0', 0, 7, 0, 0, 0, 0 }, "wanted");
            using (var stored = new StoredPayload(payload, new StorageSchema[0], payload.Length, true))
                Mapped(stored).Should().Be(2);

            payload = Bson(0x10, new byte[] { 9, 0, 0, 0, 0x0A, (byte)'w', (byte)'a', (byte)'n', (byte)'t', (byte)'e', (byte)'d', 0 }, "wAnted")
                .Take(4 + 9 + 1 + 7 + 4 + 8).Concat(new byte[] { 0 }).ToArray();
            BitConverter.GetBytes(payload.Length).CopyTo(payload, 0);
            using (var stored = new StoredPayload(payload, new StorageSchema[0], payload.Length, true))
                Mapped(stored).Should().Be(BsonValue.Null);

            BsonValue Mapped(StoredPayload stored)
            {
                var values = new MappedValues(new MappedFields(new[] { "Wanted" }));
                Compare(stored, values, new[] { "Wanted" }, "last value wins").Should().BeTrue();
                return values.ToBson(values[0]);
            }
        }

        [Fact]
        public void Damaged_array_count_reserves_no_memory_for_it()
        {
            // The count fits in the remaining bytes, but the items are not there.
            var payload = PayloadBuilder.Document(b => b.Type(BsonType.Array).Int32(4_000).Bytes(new byte[5_000].Select(_ => (byte)99).ToArray()));
            using var stored = new StoredPayload(payload, new StorageSchema[0], payload.Length, true);
            var values = new MappedValues(new MappedFields(new[] { "Skipped" }));
            Compare(stored, values, new[] { "Skipped" }, "unknown item type").Should().BeFalse();
        }

        [Fact]
        public void Field_names_must_be_present_and_distinct()
        {
            FluentActions.Invoking(() => new MappedFields(new[] { "a", null })).Should().Throw<ArgumentException>();
            FluentActions.Invoking(() => new MappedFields(new[] { "a", "A" })).Should().Throw<ArgumentException>();

            var names = new[] { "a", "b" };
            var fields = new MappedFields(names);
            names[0] = "changed";
            fields.Find("A", 1).Should().Be(0);
            fields.Find("b", 5).Should().Be(1);
            fields.Find("changed", 0).Should().Be(-1);
        }
    }
}
