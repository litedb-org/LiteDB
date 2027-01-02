using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A consumer that breaks the protocol of <see cref="CompactDocumentReader"/> must fail at once, and
    /// not as damage: it must never return another field's value or leave part of a document unchecked.
    /// </summary>
    public class CompactCursorMisuse_Tests
    {
        private struct Consumer : ICompactDocumentConsumer
        {
            private readonly Action<CompactDocumentReader> _body;
            internal Consumer(Action<CompactDocumentReader> body) => _body = body;
            public void Read(CompactDocumentReader cursor) => _body(cursor);
        }

        private static BsonDocument Sample() => new BsonDocument
        {
            ["_id"] = 1,
            ["Flag"] = true,
            ["Text"] = "abcd",
            ["Sub"] = new BsonDocument { ["Inner"] = 7, ["More"] = "x" },
            ["Items"] = new BsonArray { 1, 2 },
            ["Tail"] = BsonValue.Null
        };

        private static StoredPayload Store(BsonDocument document, bool withSchema)
        {
            var payload = CompactDecoderParity_Tests.Encode(document, withSchema, out var schemas);
            return new StoredPayload(payload, schemas, payload.Length, true, "Flag");
        }

        private static void Read(StoredPayload stored, Action<CompactDocumentReader> body)
        {
            var consumer = new Consumer(body);
            stored.Read(ref consumer);
        }

        /// <summary>Skip the fields before <paramref name="name"/> and announce that one.</summary>
        private static CompactDocumentFields At(CompactDocumentReader cursor, string name)
        {
            var fields = cursor.EnterDocument();
            while (fields.MoveNext())
            {
                if (fields.Name == name) return fields;
                cursor.SkipValue();
            }
            throw new InvalidOperationException("no such field");
        }

        private static void Finish(CompactDocumentReader cursor, CompactDocumentFields fields)
        {
            while (fields.MoveNext()) cursor.SkipValue();
        }

        private static readonly Dictionary<string, Action<CompactDocumentReader>> Cases = new Dictionary<string, Action<CompactDocumentReader>>
        {
            ["read a string as Int32"] = c => { At(c, "Text"); c.ReadType(); c.ReadInt32(); },
            ["enter an array as a document"] = c => { At(c, "Items"); c.ReadType(); c.EnterDocument(); },
            ["enter a document as an array"] = c => { At(c, "Sub"); c.ReadType(); c.EnterArray(); },
            ["read a null as a value"] = c => { At(c, "Tail"); c.ReadType(); c.ReadInt32(); },
            ["read a value without its type"] = c => { At(c, "_id"); c.ReadInt32(); },
            ["read a value twice"] = c => { At(c, "_id"); c.ReadType(); c.ReadInt32(); c.ReadInt32(); },
            ["read a type twice"] = c => { At(c, "_id"); c.ReadType(); c.ReadType(); },
            ["skip a value twice"] = c => { At(c, "_id"); c.SkipValue(); c.SkipValue(); },
            ["skip a null twice"] = c => { At(c, "Tail"); c.SkipValue(); c.SkipValue(); },
            ["skip before the first field"] = c => { c.EnterDocument(); c.SkipValue(); },
            ["move on without reading the type"] = c => { var f = At(c, "_id"); f.MoveNext(); },
            ["move on without reading the value"] = c => { var f = At(c, "_id"); c.ReadType(); f.MoveNext(); },
            ["leave the last value unread"] = c =>
            {
                At(c, "Sub"); c.ReadType();
                var sub = c.EnterDocument(); sub.MoveNext(); c.SkipValue(); sub.MoveNext(); c.ReadType(); sub.MoveNext();
            },
            ["move an outdated copy"] = c => { var f = c.EnterDocument(); var copy = f; f.MoveNext(); c.SkipValue(); copy.MoveNext(); },
            ["move the original after a copy"] = c => { var f = At(c, "_id"); c.SkipValue(); var copy = f; copy.MoveNext(); c.SkipValue(); f.MoveNext(); },
            ["read the name of an outdated copy"] = c => { var f = At(c, "_id"); var copy = f; c.SkipValue(); f.MoveNext(); _ = copy.Name; },
            ["move an outdated copy of an array"] = c =>
            {
                At(c, "Items"); c.ReadType();
                var items = c.EnterArray(); var copy = items; items.MoveNext(); c.SkipValue(); copy.MoveNext();
            },
            ["read a name before the first field"] = c => { var f = c.EnterDocument(); _ = f.Name; },
            ["never enter the document"] = c => { },
            ["enter the document twice"] = c => { c.EnterDocument(); c.EnterDocument(); },
            ["stop before the first field"] = c => c.EnterDocument(),
            ["stop after a field"] = c => { At(c, "_id"); c.SkipValue(); },
            ["stop after the last value"] = c => { At(c, "Tail"); c.SkipValue(); },
            ["stop inside a nested document"] = c => { At(c, "Sub"); c.ReadType(); var sub = c.EnterDocument(); sub.MoveNext(); c.SkipValue(); },
            ["move the parent before the nested document ends"] = c =>
            {
                var f = At(c, "Sub"); c.ReadType();
                var sub = c.EnterDocument(); sub.MoveNext(); c.SkipValue(); f.MoveNext();
            },
            ["read the parent's name in the nested document"] = c => { var f = At(c, "Sub"); c.ReadType(); c.EnterDocument(); _ = f.Name; },
            ["move the parent before the array ends"] = c =>
            {
                var f = At(c, "Items"); c.ReadType();
                var items = c.EnterArray(); items.MoveNext(); c.SkipValue(); f.MoveNext();
            },
            ["move a nested document after its end"] = c =>
            {
                At(c, "Sub"); c.ReadType();
                var sub = c.EnterDocument(); while (sub.MoveNext()) c.SkipValue(); sub.MoveNext();
            },
            ["move the document after its end"] = c => { var f = c.EnterDocument(); while (f.MoveNext()) c.SkipValue(); f.MoveNext(); },
            ["read after the end"] = c => { var f = c.EnterDocument(); while (f.MoveNext()) c.SkipValue(); c.ReadType(); }
        };

        public static IEnumerable<object[]> Names() => Cases.Keys.Select(name => new object[] { name });

        [Theory]
        [MemberData(nameof(Names))]
        public void Breaking_the_protocol_fails_and_leaves_the_reader_usable(string name)
        {
            foreach (var withSchema in new[] { false, true })
            {
                using var stored = Store(Sample(), withSchema);
                var finished = false;
                Action misuse = () => Read(stored, c => { Cases[name](c); finished = true; });
                misuse.Should().Throw<CompactCursorMisuseException>(name);
                finished.Should().Be(name.StartsWith("stop") || name.StartsWith("never"), "only an early stop is noticed at the end");
                stored.Decode(null).ToString().Should().Be(Sample().ToString());
            }
        }

        [Fact]
        public void Every_value_is_read_only_by_the_method_of_its_type()
        {
            var values = new Dictionary<BsonType, BsonValue>
            {
                [BsonType.Int32] = 1, [BsonType.Int64] = 1L, [BsonType.Double] = 1.5, [BsonType.Decimal] = 1.5m, [BsonType.String] = "text",
                [BsonType.Binary] = new byte[] { 1 }, [BsonType.Guid] = Guid.NewGuid(), [BsonType.ObjectId] = ObjectId.NewObjectId(),
                [BsonType.Boolean] = true, [BsonType.DateTime] = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
                [BsonType.Vector] = new BsonVector(new[] { 1f }), [BsonType.Null] = BsonValue.Null,
                [BsonType.MinValue] = BsonValue.MinValue, [BsonType.MaxValue] = BsonValue.MaxValue,
                [BsonType.Document] = new BsonDocument(), [BsonType.Array] = new BsonArray()
            };
            var reads = new Dictionary<BsonType, Action<CompactDocumentReader>>
            {
                [BsonType.Int32] = c => c.ReadInt32(), [BsonType.Int64] = c => c.ReadInt64(), [BsonType.Double] = c => c.ReadDouble(),
                [BsonType.Decimal] = c => c.ReadDecimal(), [BsonType.String] = c => c.ReadString(), [BsonType.Binary] = c => c.ReadBinary(),
                [BsonType.Guid] = c => c.ReadGuid(), [BsonType.ObjectId] = c => c.ReadObjectId(), [BsonType.Boolean] = c => c.ReadBoolean(),
                [BsonType.DateTime] = c => c.ReadDateTime(out _), [BsonType.Vector] = c => c.ReadVector(),
                [BsonType.Document] = c => c.EnterDocument().MoveNext(), [BsonType.Array] = c => c.EnterArray().MoveNext()
            };
            values.Count.Should().Be(Enum.GetNames(typeof(BsonType)).Length);

            foreach (var value in values)
            {
                using var stored = Store(new BsonDocument { ["_id"] = 1, ["Value"] = value.Value, ["Tail"] = 2 }, false);
                foreach (var read in reads)
                {
                    Action action = () => Read(stored, c =>
                    {
                        var fields = At(c, "Value");
                        c.ReadType().Should().Be(value.Key);
                        read.Value(c);
                        Finish(c, fields);
                    });
                    if (read.Key == value.Key) action.Should().NotThrow();
                    else action.Should().Throw<CompactCursorMisuseException>("{0} read as {1}", value.Key, read.Key);
                }
                // Skipping works with and without reading the type first.
                Read(stored, c => { var fields = At(c, "Value"); c.SkipValue(); Finish(c, fields); });
                Read(stored, c => { var fields = At(c, "Value"); c.ReadType(); c.SkipValue(); Finish(c, fields); });
            }
        }

        [Fact]
        public void Cursor_is_unusable_outside_Read()
        {
            using var stored = Store(Sample(), true);
            CompactDocumentReader cursor = null;
            var kept = default(CompactDocumentFields);
            Read(stored, c => { cursor = c; kept = c.EnterDocument(); var fields = kept; Finish(c, fields); });

            foreach (var unusable in new[] { cursor, new BufferReader(new byte[100]).Compact })
            {
                foreach (var use in new Action[] { () => unusable.EnterDocument(), () => unusable.ReadType(), () => unusable.ReadInt32(), () => unusable.SkipValue() })
                    use.Should().Throw<CompactCursorMisuseException>();
            }
            Action name = () => _ = kept.Name;
            name.Should().Throw<CompactCursorMisuseException>();

            // Fields of an earlier document do not fit a later one, at any position.
            Action earlier = () => Read(stored, c => { c.EnterDocument(); kept.MoveNext(); });
            earlier.Should().Throw<CompactCursorMisuseException>();
            Action nested = () => Read(stored, c => Read(stored, inner => Finish(inner, inner.EnterDocument())));
            nested.Should().Throw<CompactCursorMisuseException>("the inner read took the cursor away from the outer one");

            // Nor do the fields of a document whose reading failed.
            Action failed = () => Read(stored, c => { kept = At(c, "Text"); throw new FormatException(); });
            failed.Should().Throw<FormatException>();
            name.Should().Throw<CompactCursorMisuseException>();
        }

        [Fact]
        public void Siblings_do_not_add_depth()
        {
            var siblings = Enumerable.Range(0, 200).Select(i => i % 2 == 0 ? new BsonArray { i } : (BsonValue)new BsonDocument { ["a"] = i });
            var document = new BsonDocument { ["_id"] = 1, ["Flag"] = true, ["Items"] = new BsonArray(siblings) };
            using var stored = Store(document, true);
            Read(stored, c => Finish(c, c.EnterDocument()));
            stored.Decode(null).ToString().Should().Be(document.ToString());
            stored.Borrow().Single().Value.AsBoolean.Should().BeTrue();
        }

        [Theory]
        [InlineData(64, true)]
        [InlineData(65, false)]
        public void Cursor_counts_depth_itself(int depth, bool accepted)
        {
            // The deepest value is a null at the given depth; the consumer passes no depth.
            var payload = PayloadBuilder.Document(b =>
            {
                for (var i = 1; i < depth; i++) b.Type(BsonType.Document).Int32(0).Bytes(1, 0).Name("a");
                b.Type(BsonType.Null);
            });
            using var stored = new StoredPayload(payload, new StorageSchema[0], payload.Length, true, "Wanted");
            void Nested(CompactDocumentReader cursor)
            {
                var fields = cursor.EnterDocument();
                while (fields.MoveNext())
                {
                    if (cursor.ReadType() == BsonType.Document) Nested(cursor);
                    else cursor.SkipValue();
                }
            }
            Action read = () => Read(stored, Nested);
            if (accepted) read.Should().NotThrow();
            else read.Should().Throw<LiteException>().WithMessage("*Compact nesting limit.").Which.ErrorCode.Should().Be(LiteException.CORRUPT_DOCUMENT);
        }
    }
}
