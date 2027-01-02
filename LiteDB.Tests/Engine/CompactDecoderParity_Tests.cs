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
    /// Every way of reading a stored compact payload - whole, projected, borrowed or skipped, contiguous
    /// or split over data blocks - must return what <see cref="CompactCodecOracle"/> decodes, and must
    /// refuse exactly the payloads it refuses, even when the damage is in a field that is not read.
    /// </summary>
    public class CompactDecoderParity_Tests
    {
        private static readonly string[] Paths =
        {
            "_id", "Text", "text", "Sub", "Sub.Inner", "Sub.Deep.Leaf", "Items", "Items.Inner", "Flag", "When",
            "Money", "Real", "Key", "Oid", "Blob", "Vec", "Big", "Nothing", "Low", "High", "Missing", "Text.Missing"
        };

        internal static BsonDocument Sample() => new BsonDocument
        {
            ["_id"] = 1,
            ["Text"] = "héllo 世界😀",
            ["Sub"] = new BsonDocument { ["Inner"] = "inner é", ["Deep"] = new BsonDocument { ["Leaf"] = 5L } },
            ["Items"] = new BsonArray { 1, "två", new BsonDocument { ["Inner"] = false }, new BsonArray { 2.5m } },
            ["Flag"] = true,
            ["When"] = new DateTime(2026, 3, 29, 1, 2, 3, 4, DateTimeKind.Utc),
            ["Money"] = -12.340m,
            ["Real"] = -0.0,
            ["Key"] = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            ["Oid"] = new ObjectId(1, 2, 3, 4),
            ["Blob"] = new byte[] { 0, 255, 7 },
            ["Vec"] = new BsonVector(new[] { 1f, float.NaN }),
            ["Big"] = long.MinValue,
            ["Nothing"] = BsonValue.Null,
            ["Low"] = BsonValue.MinValue,
            ["High"] = BsonValue.MaxValue
        };

        internal static byte[] Encode(BsonDocument document, bool withSchema, out List<StorageSchema> schemas)
        {
            var catalog = new SchemaCatalog();
            if (withSchema) CompactCodec_Tests.Encode(document, catalog);
            var payload = CompactCodec_Tests.Encode(document, catalog);
            schemas = catalog.Schemas.ToList();
            schemas.Any().Should().Be(withSchema);
            return payload;
        }

        private static void Same(BsonValue expected, BsonValue actual, string because)
        {
            var diffs = new List<string>();
            CompactStorageDifferential_Tests.Compare(expected, actual, "$", diffs);
            diffs.Should().BeEmpty(because);
        }

        private static BsonValue Follow(BsonValue value, string path)
        {
            foreach (var name in path.Split('.')) value = value.IsDocument ? value.AsDocument[name] : BsonValue.Null;
            return value;
        }

        private static void SameBorrowed(BsonDocument expected, (BsonType Type, BsonValue Value)[] actual, string[] paths, string because)
        {
            for (var i = 0; i < paths.Length; i++)
            {
                var value = Follow(expected, paths[i]);
                actual[i].Type.Should().Be(value.Type, "{0}: {1}", paths[i], because);
                if (actual[i].Value != null) Same(value, actual[i].Value, paths[i] + ": " + because);
                else new[] { BsonType.Document, BsonType.Array, BsonType.Binary, BsonType.ObjectId, BsonType.Vector }.Should().Contain(value.Type);
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Every_block_split_reads_the_same_values(bool withSchema, bool utcDate)
        {
            var payload = Encode(Sample(), withSchema, out var schemas);
            foreach (var blockSize in Enumerable.Range(1, 24).Concat(new[] { payload.Length - 1, payload.Length }))
            {
                using var stored = new StoredPayload(payload, schemas, blockSize, utcDate, Paths);
                var because = $"block size {blockSize}";
                var expected = CompactCodecOracle.Decode(payload, stored.Schemas, utcDate);
                Same(expected, stored.Decode(null), because);
                Same(expected, stored.Decode(new HashSet<string>()), because);
                foreach (var name in expected.Keys.Concat(new[] { "Missing", "TEXT" }))
                {
                    var fields = new HashSet<string> { name, "_id" };
                    Same(CompactCodecOracle.Decode(payload, stored.Schemas, utcDate, fields), stored.Decode(fields), because);
                }
                SameBorrowed(expected, stored.Borrow(), Paths, because);
            }
        }

        [Fact]
        public void Generated_documents_read_the_same_values_on_every_path()
        {
            var catalog = new SchemaCatalog();
            var random = new Random(77);
            var read = 0;
            foreach (var document in CompactStorageDifferential_Tests.Generate(2026, 180).Concat(CompactEncoderParity_Tests.Edges()))
            {
                byte[] payload;
                try { payload = CompactCodec_Tests.Encode(document, catalog); }
                catch (Exception ex) when (ex is NotSupportedException || ex is ArgumentException || ex is LiteException) { continue; }
                if (payload == null) continue; // stored as BSON
                var paths = document.Keys.Where(name => name.Length > 0 && name.All(c => c < 128 && c != '.')).Take(60).DefaultIfEmpty("none").ToArray();
                var utcDate = read++ % 2 == 0;
                var blockSize = Math.Min(DataService.MAX_DATA_BYTES_PER_PAGE, Math.Max(payload.Length / 60, 1 + random.Next(200)));
                foreach (var size in new[] { DataService.MAX_DATA_BYTES_PER_PAGE, blockSize })
                {
                    using var stored = new StoredPayload(payload, catalog.Schemas, size, utcDate, paths);
                    var because = $"document {read}, block size {size}";
                    var expected = CompactCodecOracle.Decode(payload, catalog, utcDate);
                    Same(expected, stored.Decode(null), because);
                    var fields = new HashSet<string>(expected.Keys.Where(_ => random.Next(3) == 0).DefaultIfEmpty("none"));
                    Same(CompactCodecOracle.Decode(payload, catalog, utcDate, fields), stored.Decode(fields), because);
                    stored.Decode(new HashSet<string> { "no such field" }).Count.Should().Be(0, because);
                    SameBorrowed(expected, stored.Borrow(), paths, because);
                }
            }
            read.Should().BeGreaterThan(180);
        }

        public static IEnumerable<object[]> Zero_length_values() => new[]
        {
            new object[] { (BsonValue)"" }, new object[] { (BsonValue)new byte[0] }, new object[] { new BsonArray() },
            new object[] { new BsonDocument() }, new object[] { new BsonVector(new float[0]) }, new object[] { BsonValue.Null }
        };

        [Theory]
        [MemberData(nameof(Zero_length_values))]
        public void Zero_length_value_at_the_end_of_the_last_block_is_readable_on_every_path(BsonValue last)
        {
            foreach (var withSchema in new[] { false, true })
            {
                var payload = Encode(new BsonDocument { ["_id"] = 1, ["Nested"] = new BsonArray { "", last }, ["Last"] = last }, withSchema, out var schemas);
                foreach (var blockSize in new[] { payload.Length, 3 })
                {
                    foreach (var paths in new[] { new[] { "_id" }, new[] { "Last" }, new[] { "Last.Inner" } })
                    {
                        using var stored = new StoredPayload(payload, schemas, blockSize, true, paths);
                        var expected = CompactCodecOracle.Decode(payload, stored.Schemas, true);
                        Same(expected, stored.Decode(null), "whole");
                        stored.Decode(new HashSet<string> { "_id" }).Count.Should().Be(1);
                        SameBorrowed(expected, stored.Borrow(), paths, "borrowed");
                    }
                }
            }
        }

        [Theory]
        [InlineData(false, 0)]
        [InlineData(false, 5)]
        [InlineData(true, 0)]
        [InlineData(true, 5)]
        public void Damage_at_every_byte_is_refused_or_read_like_the_oracle_on_every_path(bool withSchema, int blockSize)
        {
            var payload = Encode(Sample(), withSchema, out var schemas);
            // One wanted field per run, so almost all damage lands in fields that are only skipped.
            var paths = new[] { "Flag", "Sub.Inner" };
            var nothing = new HashSet<string> { "Missing" };
            var one = new HashSet<string> { "Flag" };
            using var stored = new StoredPayload(payload, schemas, blockSize == 0 ? payload.Length : blockSize, true, paths);
            int refused = 0, accepted = 0;

            for (var position = 0; position < payload.Length; position++)
            {
                foreach (var damage in new Func<byte, byte>[] { b => (byte)(b ^ 1), b => (byte)(b ^ 0x20), b => (byte)(b ^ 0x80), b => 0, b => 0xFF })
                {
                    var damaged = (byte[])payload.Clone();
                    damaged[position] = damage(payload[position]);
                    // Values from 5 up are BSON lengths: another codec, not a damaged compact payload.
                    if (position < 4 && BitConverter.ToInt32(damaged, 0) >= 5) continue;
                    stored.Store(damaged);
                    var because = $"byte {position} = {damaged[position]:X2}";

                    BsonDocument expected = null;
                    try { expected = CompactCodecOracle.Decode(damaged, stored.Schemas, true); }
                    catch (Exception) { }

                    if (expected == null)
                    {
                        refused++;
                        // The first bytes say which codec wrote the document, so damage there is not that of a compact one.
                        var refuse = position < 4 ? (Action<Action, string>)RefusedCodec : Refused;
                        refuse(() => stored.Decode(null), because);
                        refuse(() => stored.Decode(one), because);
                        refuse(() => stored.Decode(nothing), because);
                        refuse(() => stored.Borrow(), because);
                    }
                    else
                    {
                        accepted++;
                        Same(expected, stored.Decode(null), because);
                        Same(CompactCodecOracle.Decode(damaged, stored.Schemas, true, one), stored.Decode(one), because);
                        stored.Decode(nothing).Count.Should().Be(expected.ContainsKey("Missing") ? 1 : 0, because);
                        SameBorrowed(expected, stored.Borrow(), paths, because);
                    }
                }
            }
            refused.Should().BeGreaterThan(200);
            accepted.Should().BeGreaterThan(200);
        }

        private static void RefusedCodec(Action read, string because) =>
            read.Should().Throw<LiteException>(because).Which.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE, because);

        private static void Refused(Action read, string because)
        {
            LiteException error = null;
            try { read(); }
            catch (LiteException ex) { error = ex; }
            (error?.ErrorCode).Should().Be(LiteException.CORRUPT_DOCUMENT, because);
            error.Message.Should().Contain("Corrupt compact document in collection 'docs', schema ");
            error.InnerException.Should().NotBeOfType<NullReferenceException>("damage must be found by a check: {0}", because);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Every_truncation_and_wrong_declared_length_is_refused_on_every_path(bool withSchema)
        {
            var payload = Encode(Sample(), withSchema, out var schemas);
            for (var length = 4; length <= payload.Length + 1; length++)
            {
                if (length == payload.Length) continue;
                foreach (var declared in new[] { payload.Length, length })
                {
                    var damaged = new byte[length];
                    Buffer.BlockCopy(payload, 0, damaged, 0, Math.Min(length, payload.Length));
                    if (length >= 10) BitConverter.GetBytes(length > payload.Length ? length : declared).CopyTo(damaged, 6);
                    using var stored = new StoredPayload(damaged, schemas, 64, true, "Flag");
                    var because = $"{length} bytes declared as {declared}";
                    Action oracle = () => CompactCodecOracle.Decode(damaged, stored.Schemas, true);
                    oracle.Should().Throw<Exception>(because);
                    Refused(() => stored.Decode(null), because);
                    Refused(() => stored.Decode(new HashSet<string> { "Missing" }), because);
                    Refused(() => stored.Borrow(), because);
                }
            }
        }

        public static IEnumerable<object[]> Malformed()
        {
            object[] Case(string name, Action<PayloadBuilder> skipped) => new object[] { name, PayloadBuilder.Document(skipped) };
            yield return Case("control", b => b.Type(BsonType.Int32).Int32(1));
            yield return Case("unknown type", b => b.Type((BsonType)99));
            yield return Case("boolean 2", b => b.Type(BsonType.Boolean).Bytes(2));
            yield return Case("decimal flags", b => b.Type(BsonType.Decimal).Int32(1).Int32(0).Int32(0).Int32(1));
            yield return Case("decimal scale", b => b.Type(BsonType.Decimal).Int32(1).Int32(0).Int32(0).Int32(29 << 16));
            yield return Case("invalid UTF-8", b => b.Type(BsonType.String).Int32(2).Bytes(0xC3, 0x28));
            yield return Case("overlong UTF-8", b => b.Type(BsonType.String).Int32(2).Bytes(0xC0, 0x80));
            yield return Case("surrogate UTF-8", b => b.Type(BsonType.String).Int32(3).Bytes(0xED, 0xA0, 0x80));
            yield return Case("cut UTF-8", b => b.Type(BsonType.String).Int32(3).Bytes((byte)'a', 0xE4, 0xB8));
            yield return Case("negative string length", b => b.Type(BsonType.String).Int32(-1));
            yield return Case("huge string length", b => b.Type(BsonType.String).Int32(int.MaxValue));
            yield return Case("negative binary length", b => b.Type(BsonType.Binary).Int32(-1));
            yield return Case("huge binary length", b => b.Type(BsonType.Binary).Int32(int.MaxValue));
            yield return Case("negative array count", b => b.Type(BsonType.Array).Int32(-1));
            yield return Case("huge array count", b => b.Type(BsonType.Array).Int32(int.MaxValue));
            yield return Case("huge vector", b => b.Type(BsonType.Vector).Bytes(0xFF, 0xFF));
            yield return Case("bad array item", b => b.Type(BsonType.Array).Int32(2).Type(BsonType.Null).Type(BsonType.Boolean).Bytes(9));
            yield return Case("unknown schema", b => b.Type(BsonType.Document).Int32(200).Int32(0).Int32(0));
            yield return Case("huge field count", b => b.Type(BsonType.Document).Int32(0).Bytes(0xFF, 0xFF));
            yield return Case("nul in nested name", b => b.Type(BsonType.Document).Int32(0).Bytes(1, 0).Name("a\0").Type(BsonType.Null));
            yield return Case("invalid nested name", b => b.Type(BsonType.Document).Int32(0).Bytes(1, 0).Bytes(1, 0, 0xFF).Type(BsonType.Null));
            yield return Case("duplicate nested name", b => b.Type(BsonType.Document).Int32(0).Bytes(2, 0)
                .Name("Dup").Type(BsonType.Null).Name("dUP").Type(BsonType.Null));
            yield return Case("duplicate non-ASCII name", b => b.Type(BsonType.Document).Int32(0).Bytes(2, 0)
                .Name("Straße É").Type(BsonType.Null).Name("STRAßE é").Type(BsonType.Null));
            yield return Case("same names in siblings", b => b.Type(BsonType.Array).Int32(2)
                .Type(BsonType.Document).Int32(0).Bytes(2, 0).Name("a").Type(BsonType.Null).Name("b").Type(BsonType.Null)
                .Type(BsonType.Document).Int32(0).Bytes(2, 0).Name("a").Type(BsonType.Null).Name("b").Type(BsonType.Null));
            yield return Case("same names in parent and child", b => b.Type(BsonType.Document).Int32(0).Bytes(2, 0)
                .Name("a").Type(BsonType.Document).Int32(0).Bytes(2, 0).Name("a").Type(BsonType.Null).Name("b").Type(BsonType.Null)
                .Name("b").Type(BsonType.Null));
            foreach (var depth in new[] { 62, 63, 64, 65, 200 })
                yield return Case("arrays nested " + depth, b =>
                {
                    for (var i = 0; i < depth; i++) b.Type(BsonType.Array).Int32(1);
                    b.Type(BsonType.Null);
                });
            yield return new object[] { "duplicate root name", PayloadBuilder.Document(b => b.Type(BsonType.Null), "WANTED") };
            yield return new object[] { "duplicate unselected root name", PayloadBuilder.Document(
                b => b.Type(BsonType.Null).Name("SKIPPED").Type(BsonType.Null), fields: 4) };
        }

        [Fact]
        public void Invalid_name_is_refused_after_the_reader_cached_the_valid_one()
        {
            var payload = PayloadBuilder.Document(b => b.Type(BsonType.Document).Int32(0).Bytes(1, 0).Name("Nested").Type(BsonType.Null));
            using var stored = new StoredPayload(payload, new StorageSchema[0], payload.Length, true, "Wanted");
            for (var i = 0; i < 3; i++)
            {
                stored.Decode(null).Count.Should().Be(3);
                stored.Borrow().Single().Value.AsInt32.Should().Be(2);
            }
            foreach (var name in new[] { "Skipped", "Nested" })
            {
                var damaged = (byte[])payload.Clone();
                var start = StorageSchema.Utf8.GetString(payload.Select(b => b < 128 ? b : (byte)'?').ToArray()).IndexOf(name, StringComparison.Ordinal);
                damaged[start + 2] = 0xFF;
                stored.Store(damaged);
                Refused(() => stored.Decode(null), name);
                Refused(() => stored.Decode(new HashSet<string> { "Wanted" }), name);
                Refused(() => stored.Borrow(), name);
            }
        }

        [Theory]
        [MemberData(nameof(Malformed))]
        public void Malformed_unread_field_is_judged_like_the_oracle_on_every_path(string name, byte[] payload)
        {
            foreach (var blockSize in new[] { payload.Length, 3 })
            {
                using var stored = new StoredPayload(payload, new StorageSchema[0], blockSize, true, "Wanted");
                BsonDocument expected = null;
                try { expected = CompactCodecOracle.Decode(payload, stored.Schemas, true); }
                catch (Exception) { }
                (expected != null).Should().Be(name == "control" || name.StartsWith("same names") || name == "arrays nested 62" || name == "arrays nested 63", name);
                var wanted = new HashSet<string> { "Wanted" };
                if (expected == null)
                {
                    Refused(() => stored.Decode(null), name);
                    Refused(() => stored.Decode(wanted), name);
                    Refused(() => stored.Borrow(), name);
                }
                else
                {
                    Same(expected, stored.Decode(null), name);
                    stored.Decode(wanted)["Wanted"].AsInt32.Should().Be(2);
                    stored.Borrow().Single().Value.AsInt32.Should().Be(2);
                }
            }
        }
    }
}
