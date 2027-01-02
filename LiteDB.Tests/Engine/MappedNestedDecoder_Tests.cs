using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Nested entities and arrays are read into slots of their own. They must have the values of the whole document
    /// and must refuse the same payloads with the same exception.
    /// </summary>
    public class MappedNestedDecoder_Tests
    {
        public enum Format { Bson, Inline, Schema }

        // The fields of Sample(): an entity that holds one of another type, and arrays of a third and of itself.
        private static readonly string[][] Entities =
        {
            new[] { "_id", "Text", "Home", "Lines", "Missing", "Last" },
            new[] { "City", "Deep", "Items" },
            new[] { "Sku", "Next", "Missing" }
        };

        private static readonly int[][] Nested =
        {
            new[] { 0, 0, 1, 2, 1, 0 },
            new[] { 0, 2, 0 },
            new[] { 0, 2, 2 }
        };

        private static MappedValues Slots() => new MappedValues(MappedFields.Create(Entities, Nested));

        // Each line has a name of its own, because a shape that repeats gets a schema even within one document.
        private static BsonDocument Line(int number) => new BsonDocument { ["Unmapped" + number] = new BsonArray { "x", number }, ["Sku"] = "sku é " + number };

        private static BsonDocument Sample()
        {
            var last = Line(4);
            last["Next"] = new BsonArray { new BsonArray { Line(5) }, BsonValue.Null };
            last["next to it"] = 2.5;
            var line = Line(1);
            line["Next"] = Line(2);
            return new BsonDocument
            {
                ["_id"] = 1,
                ["Text"] = "héllo",
                ["Home"] = new BsonDocument
                {
                    ["Other"] = new BsonDocument { ["City"] = "not this one" }, ["Items"] = new BsonArray { 1, "två", new BsonDocument { ["Amount"] = 1.5m }, new BsonArray() },
                    ["Deep"] = Line(3), ["City"] = "Wien"
                },
                ["Lines"] = new BsonArray { line, BsonValue.Null, 7, new BsonDocument(), last },
                ["Skipped"] = new BsonDocument { ["Sku"] = "x" },
                ["Last"] = new BsonDocument { ["Text"] = "a whole document" }
            };
        }

        private static byte[] Encode(BsonDocument document, Format format, out List<StorageSchema> schemas)
        {
            schemas = new List<StorageSchema>();
            return format == Format.Bson ? BsonSerializer.Serialize(document)
                : CompactDecoderParity_Tests.Encode(document, format == Format.Schema, out schemas);
        }

        /// <summary>The slots of an entity as a document.</summary>
        private static BsonDocument Entity(MappedValues values, int entity, int first)
        {
            var document = new BsonDocument();
            for (var i = 0; i < Entities[entity].Length; i++)
                if (values[first + i].IsPresent) document[Entities[entity][i]] = Value(values, Nested[entity][i], first + i);
            return document;
        }

        private static BsonValue Value(MappedValues values, int entity, int position)
        {
            var value = values[position];
            if (value.Type == BsonType.Document && entity != 0) return Entity(values, entity, value.Bits.First);
            if (value.Type != BsonType.Array) return values.ToBson(value);
            var array = new BsonArray();
            for (int i = 0, item = value.Bits.First; i < value.Bits.Count; i++, item = values.NextItem(item)) array.Add(Value(values, entity, item));
            return array;
        }

        /// <summary>The fields an entity has, of a whole document.</summary>
        private static BsonValue Select(BsonValue value, int entity)
        {
            if (value.IsArray) return new BsonArray(value.AsArray.Select(item => Select(item, entity)));
            if (!value.IsDocument || entity < 0) return value;
            var selected = new BsonDocument();
            for (var i = 0; i < Entities[entity].Length; i++)
                if (value.AsDocument.TryGetValue(Entities[entity][i], out var field)) selected[Entities[entity][i]] = Select(field, Nested[entity][i] == 0 ? -1 : Nested[entity][i]);
            return selected;
        }

        private static (BsonValue Value, string Error) Outcome(Func<BsonValue> read)
        {
            try { return (read(), null); }
            catch (Exception ex)
            {
                return (null, ex.GetType().Name + "/" + (ex as LiteException)?.ErrorCode + "/" + ex.InnerException?.GetType().Name + "/" + ex.Message);
            }
        }

        private static bool Compare(StoredPayload stored, MappedValues values, string because)
        {
            var (expected, expectedError) = Outcome(() => Select(stored.Decode(null), 0));
            var (actual, actualError) = Outcome(() =>
            {
                stored.ReadMapped(values);
                return Entity(values, 0, 0);
            });

            actualError.Should().Be(expectedError, because);
            if (expected == null) return false;
            var differences = new List<string>();
            CompactStorageDifferential_Tests.Compare(expected, actual, "$", differences);
            differences.Should().BeEmpty(because);
            return true;
        }

        [Theory]
        [InlineData(Format.Bson)]
        [InlineData(Format.Inline)]
        [InlineData(Format.Schema)]
        public void Every_block_split_reads_the_values_of_the_document(Format format)
        {
            var payload = Encode(Sample(), format, out var schemas);
            foreach (var blockSize in Enumerable.Range(1, 24).Concat(new[] { payload.Length - 1, payload.Length }))
            {
                using var stored = new StoredPayload(payload, schemas, blockSize, true);
                var values = Slots();
                for (var read = 0; read < 2; read++) Compare(stored, values, $"block size {blockSize}, read {read}").Should().BeTrue();
                Entity(values, 0, 0)["Lines"][4]["Next"][0][0]["Sku"].AsString.Should().Be("sku é 5");
            }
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
            var payload = Encode(Sample(), format, out var schemas);
            using var stored = new StoredPayload(payload, schemas, blockSize == 0 ? payload.Length : blockSize, true);
            var values = Slots();
            int refused = 0, accepted = 0;
            for (var position = 0; position < payload.Length; position++)
            {
                foreach (var damage in new Func<byte, byte>[] { b => (byte)(b ^ 1), b => (byte)(b ^ 0x20), b => (byte)(b ^ 0x80), b => 0, b => 0xFF })
                {
                    var damaged = (byte[])payload.Clone();
                    damaged[position] = damage(payload[position]);
                    stored.Store(damaged);
                    if (Compare(stored, values, $"byte {position} = {damaged[position]:X2}")) accepted++;
                    else refused++;
                }
            }
            refused.Should().BeGreaterThan(200);
            accepted.Should().BeGreaterThan(200);

            stored.Store(payload);
            Compare(stored, values, "the slots after damaged documents").Should().BeTrue();
        }

        [Theory]
        [InlineData(Format.Bson)]
        [InlineData(Format.Inline)]
        [InlineData(Format.Schema)]
        public void Every_truncation_is_refused_like_the_document(Format format)
        {
            var payload = Encode(Sample(), format, out var schemas);
            var values = Slots();
            for (var length = 4; length < payload.Length; length++)
            {
                using var stored = new StoredPayload(payload.Take(length).ToArray(), schemas, 64, true);
                Compare(stored, values, $"{length} bytes").Should().BeFalse();
            }
        }

        // Documents, or documents in arrays, inside each other. Both have a level of their own.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Nesting_ends_where_it_ends_for_the_document(bool arrays)
        {
            byte[] Container(params byte[] elements) => BitConverter.GetBytes(elements.Length + 5).Concat(elements).Concat(new byte[] { 0 }).ToArray();
            byte[] Element(byte type, string name, byte[] value) => new[] { type }.Concat(name.Select(c => (byte)c)).Concat(new byte[] { 0 }).Concat(value).ToArray();

            var readable = 0;
            foreach (var depth in Enumerable.Range(1, 4).Concat(Enumerable.Range(120, 20)).Concat(Enumerable.Range(250, 12)))
            {
                var inner = Container();
                for (var i = 1; i < depth; i++)
                    inner = arrays ? Container(Element(0x04, "Next", Container(Element(0x03, "0", inner)))) : Container(Element(0x03, "Next", inner));
                var payload = Container(Element(0x03, "Lines", inner));
                using var stored = new StoredPayload(payload, new StorageSchema[0], Math.Min(payload.Length, DataService.MAX_DATA_BYTES_PER_PAGE), true);
                if (Compare(stored, Slots(), $"depth {depth}")) readable++;
            }
            readable.Should().Be(36, "stored documents are read at any depth that the stack allows");
        }

        [Fact]
        public void A_repeated_nested_name_is_judged_like_the_document()
        {
            // { Home: { City: [null], city: [null] }, home: { Deep: null } } as BSON keeps the last of each. Compact storage refuses it.
            byte[] Container(params byte[] elements) => BitConverter.GetBytes(elements.Length + 5).Concat(elements).Concat(new byte[] { 0 }).ToArray();
            byte[] Element(byte type, string name, params byte[] value) => new[] { type }.Concat(name.Select(c => (byte)c)).Concat(new byte[] { 0 }).Concat(value).ToArray();
            var item = Container(Element(0x0A, "0"));
            var first = Element(0x03, "Home", Container(Element(0x04, "City", item).Concat(Element(0x04, "city", item)).ToArray()));
            foreach (var second in new[] { new byte[0], Element(0x03, "home", Container(Element(0x0A, "Deep"))), Element(0x0A, "HOME") })
            {
                var payload = Container(first.Concat(second).ToArray());
                using var stored = new StoredPayload(payload, new StorageSchema[0], payload.Length, true);
                Compare(stored, Slots(), second.Length + " more bytes").Should().BeTrue();
            }

            var compact = PayloadBuilder.Document(b => b.Type(BsonType.Document).Int32(0).Bytes(2, 0)
                .Name("City").Type(BsonType.Null).Name("city").Type(BsonType.Null), "Home");
            using var refused = new StoredPayload(compact, new StorageSchema[0], compact.Length, true);
            Compare(refused, Slots(), "compact").Should().BeFalse();
        }

        [Fact]
        public void Descriptions_of_entities_must_fit_together()
        {
            void Refused(string[][] entities, int[][] nested) =>
                FluentActions.Invoking(() => MappedFields.Create(entities, nested)).Should().Throw<ArgumentException>();

            Refused(new string[0][], new int[0][]);
            Refused(new[] { new[] { "a" } }, new int[0][]);
            Refused(new[] { new[] { "a" } }, new[] { new int[0] });
            Refused(new[] { new[] { "a" } }, new int[][] { null });
            Refused(new string[][] { null }, new[] { new int[0] });
            Refused(new[] { new[] { "a" } }, new[] { new[] { 1 } });
            Refused(new[] { new[] { "a" } }, new[] { new[] { -1 } });
            Refused(new[] { new[] { "a", "A" } }, new[] { new[] { 0, 0 } });

            var fields = MappedFields.Create(Entities, Nested);
            fields.Nested(0).Should().BeNull();
            fields.Nested(3).Nested(1).Should().BeSameAs(fields.Nested(3), "an entity that contains itself has one description");
        }
    }
}
