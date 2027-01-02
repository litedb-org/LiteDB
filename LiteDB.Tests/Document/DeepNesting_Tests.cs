using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Document
{
    /// <summary>
    /// Stored documents may nest deeper than the write limit (#2981). Decoding them needs no stack, and every
    /// recursive operation on them ends with an exception, never with the process.
    /// </summary>
    public class DeepNesting_Tests
    {
        private const int Limit = BufferReader.MAX_BSON_NESTING_DEPTH;
        private const int BeyondAnyStack = 200_000;

        private class Node { public Node next { get; set; } public bool leaf { get; set; } }

        private class ConstructedNode
        {
            public ConstructedNode(ConstructedNode next, bool leaf) { this.next = next; this.leaf = leaf; }
            public ConstructedNode next { get; }
            public bool leaf { get; }
        }

        public static IEnumerable<object[]> RecursiveOperations() => Operations.Keys.Select(x => new object[] { x });

        private static readonly Dictionary<string, Action<BsonDocument, BsonDocument>> Operations = new Dictionary<string, Action<BsonDocument, BsonDocument>>
        {
            ["json"] = (x, _) => x.ToString(),
            ["pretty json"] = (x, _) => new JsonWriter(TextWriter.Null) { Pretty = true, Indent = 0 }.Serialize(x),
            ["bson"] = (x, _) => BsonSerializer.Serialize(x),
            ["compare"] = (x, y) => x.CompareTo(y),
            ["equals"] = (x, y) => x.Equals(y),
            ["hash code"] = (x, _) => x.GetHashCode(),
            ["query value"] = (x, _) => Query.EQ("Value", x),
            // builds no text from the value, so only the copy of the parameters recurses
            ["query parameter"] = (x, _) => Query.And(BsonExpression.Create("a = @0", x), BsonExpression.Create("b = 1")),
            ["dictionary"] = (x, _) => new BsonMapper().Deserialize<Dictionary<string, object>>(x),
            ["entity"] = (x, _) => new BsonMapper().Deserialize<Node>(x["Value"]),
            ["constructed entity"] = (x, _) => new BsonMapper().Deserialize<ConstructedNode>(x["Value"]),
        };

        [Theory]
        [MemberData(nameof(RecursiveOperations))]
        public void Recursive_operation_refuses_instead_of_ending_the_process(string name)
        {
            foreach (var array in new[] { false, true })
            {
                if (array && name.EndsWith("entity")) continue;
                var one = NestedDocuments.Create(1, BeyondAnyStack, _ => array);
                var two = NestedDocuments.Create(1, BeyondAnyStack, _ => array);
                NestedDocuments.RunWithStack(1024, () =>
                {
                    for (var i = 0; i < 2; i++)
                    {
                        Action operation = () => Operations[name](one, two);
                        operation.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
                    }

                    var supported = NestedDocuments.Create(1, Limit, _ => array);
                    Operations[name](supported, NestedDocuments.Create(1, Limit, _ => array));
                });
            }
        }

        [Fact]
        public void Converting_a_circular_collection_refuses()
        {
            NestedDocuments.RunWithStack(1024, () =>
            {
                var list = new List<object>();
                list.Add(list);
                var dictionary = new Dictionary<string, object>();
                dictionary["self"] = dictionary;
                foreach (object value in new object[] { list, dictionary })
                {
                    Action convert = () => new BsonValue(value);
                    convert.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
                }
            });
        }

        [Fact]
        public void Refusal_leaves_no_state_on_the_thread()
        {
            var document = NestedDocuments.Create(1, 5000);
            NestedDocuments.RunWithLowStack(() =>
            {
                Action hash = () => document.GetHashCode();
                hash.Should().Throw<LiteException>();
                // true for the outermost container on a low stack only
                NestingGuard.Enter().Should().BeTrue();
                NestingGuard.Exit();
            });
        }

        // The compact encoder recurses, so it could end the process where the stack is low.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Documents_are_stored_as_bson_where_the_stack_is_low(bool lowStack)
        {
            using var stream = new MemoryStream();
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, CompactStorage = CompactStorageMode.Compact }));
            var documents = Enumerable.Range(1, 10).Select(x => NestedDocuments.Create(x, 60)).ToList();
            // names worth a schema, which is what makes the compact form smaller
            foreach (var document in documents)
            {
                for (var i = 0; i < 20; i++) document["RepeatedPropertyName" + i] = i;
            }

            Action insert = () => db.GetCollection("rows").Insert(documents).Should().Be(documents.Count);
            if (lowStack) NestedDocuments.RunWithLowStack(insert);
            else insert();
            db.Checkpoint();

            var bytes = stream.ToArray();
            var compact = Enumerable.Range(0, bytes.Length - 3).Count(x => BitConverter.ToInt32(bytes, x) == CompactDocumentWriter.Magic);
            // a schema is admitted once its shape was seen before
            (compact > documents.Count / 2).Should().Be(!lowStack, "{0} documents are compact", compact);
            if (lowStack) compact.Should().Be(0);
            db.GetCollection("rows").FindAll().Select(x => x.ToString()).Should().Equal(documents.Select(x => x.ToString()));
        }

        // new BsonValue(object) wraps the container in a plain value. The size cached by an earlier count was written
        // for it, which stored a document that could not be read.
        [Fact]
        public void Changed_values_are_counted_again_on_a_small_stack()
        {
            var wrapped = new BsonValue((object)new Dictionary<string, BsonValue> { ["x"] = "a" });
            var list = new BsonValue((object)new List<BsonValue> { 1 });
            var plain = new BsonDocument { ["x"] = "a" };
            var document = new BsonDocument { ["_id"] = 1, ["wrapped"] = wrapped, ["list"] = list, ["plain"] = plain, ["again"] = wrapped };

            using var db = new LiteDatabase(new MemoryStream());
            db.GetCollection("rows").Insert(document);
            wrapped.AsDocument["x"] = new string('b', 300);
            wrapped.AsDocument["y"] = new BsonValue((object)new Dictionary<string, BsonValue> { ["z"] = 1 });
            list.AsArray.Add("two");
            plain["x"] = new string('c', 300);

            NestedDocuments.RunWithLowStack(() => db.GetCollection("rows").Update(document).Should().BeTrue());
            db.GetCollection("rows").FindById(1).ToString().Should().Be(document.ToString());
        }

        [Fact]
        public void Deepest_supported_document_is_read_on_a_small_stack()
        {
            foreach (var array in new[] { false, true })
            {
                var bytes = BsonSerializer.Serialize(NestedDocuments.Create(1, Limit, _ => array));
                NestedDocuments.RunWithLowStack(() => NestedDocuments.Depth(Read(bytes, 8192, true)).Should().Be(Limit));
            }
        }

        // It did not ask for the stack, as only readers of stored documents did.
        [Theory]
        [InlineData(0)]
        [InlineData(16)]
        [InlineData(24)]
        public void Public_bson_reader_keeps_its_limit_where_the_stack_is_low(int kilobytesUsed)
        {
            var deepest = BsonSerializer.Serialize(NestedDocuments.Create(1, 256));
            var mixed = BsonSerializer.Serialize(NestedDocuments.Create(1, 256, level => level % 2 == 0));
            var tooDeep = BsonSerializer.Serialize(NestedDocuments.Create(1, 257));

            NestedDocuments.RunWithLowStack(() => NestedDocuments.UseStack(kilobytesUsed, () =>
            {
                NestedDocuments.Depth(BsonSerializer.Deserialize(deepest)).Should().Be(256);
                NestedDocuments.Depth(BsonSerializer.Deserialize(mixed)).Should().Be(256);
                Assert.Throws<LiteException>(() => BsonSerializer.Deserialize(tooDeep)).Message.Should().Contain("nesting depth");

                // the rest is skipped
                var id = new HashSet<string> { "_id" };
                BsonSerializer.Deserialize(deepest, fields: id).Keys.Should().Equal("_id");
                Assert.Throws<LiteException>(() => BsonSerializer.Deserialize(tooDeep, fields: id)).Message.Should().Contain("nesting depth");
            }));
        }

        [Fact]
        public void Pretty_and_compact_json_and_bson_refuse_a_circular_reference()
        {
            var document = new BsonDocument { ["_id"] = 1 };
            document["self"] = new BsonArray { document, document };
            NestedDocuments.RunWithStack(1024, () =>
            {
                foreach (var name in new[] { "json", "pretty json", "bson", "compare", "hash code", "query parameter" })
                {
                    Action operation = () => Operations[name](document, new BsonDocument(document));
                    operation.Should().Throw<LiteException>(name).Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
                }
            });
        }

        [Theory]
        [InlineData('[', ']')]
        [InlineData('{', '}')]
        public void Reading_deep_json_refuses_instead_of_ending_the_process(char open, char close)
        {
            string Text(int depth) => string.Concat(Enumerable.Repeat(open == '[' ? "[" : "{\"a\":", depth)) + "1" + new string(close, depth);

            NestedDocuments.RunWithStack(1024, () =>
            {
                Action parse = () => JsonSerializer.Deserialize(Text(BeyondAnyStack));
                parse.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
                JsonSerializer.Deserialize(Text(1000)).ToString().Should().Be(Text(1000));

                using var db = new LiteDatabase(new MemoryStream());
                Action insert = () => db.Execute("INSERT INTO rows VALUES {_id: 1, v: " + Text(BeyondAnyStack) + "}");
                insert.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            });
        }

        // The rollback runs on top of the stack that the refused document has used up. Each rethrow on the way costs some of
        // the little that is left, so one too many ends the process.
        [Theory]
        [InlineData("INSERT INTO rows VALUES {_id: 2, v: ")]
        [InlineData("INSERT INTO rows VALUES {_id: 2}, {_id: 3, v: ")]
        public void A_statement_with_deep_json_is_rolled_back_on_the_stack_that_is_left(string statement)
        {
            NestedDocuments.RunWithStack(1024, () =>
            {
                using var db = new LiteDatabase(new MemoryStream());
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                Action execute = () => db.Execute(statement + new string('[', BeyondAnyStack) + "1" + new string(']', BeyondAnyStack) + "}");
                execute.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
                db.GetCollection("rows").Count().Should().Be(1);
            });
        }

        // Encoding continues without recursion where the stack runs low: from the start on the low stack, never on the
        // large one, and somewhere in the middle on the others.
        [Fact]
        public void Encoders_write_the_same_on_every_stack_size()
        {
            foreach (var array in new[] { false, true })
            {
                // more levels than the recursive methods have stack for, so each must hand over on the way down
                var pure = NestedDocuments.Create(1, 20_000, _ => array);
                NestedDocuments.RunWithStack(1024, () => NestedDocuments.Depth(Read(BsonSerializer.Serialize(pure), 8192, true)).Should().Be(20_000));
            }

            var value = (BsonValue)AllTypes();
            for (var level = 0; level < 3000; level++)
            {
                value = level % 3 == 0
                    ? new BsonArray(Enumerable.Repeat((BsonValue)level, level % 13).Concat(new BsonValue[] { value, new BsonDocument(), new BsonArray(), (BsonValue)"x" }))
                    : new BsonDocument { ["before"] = level, ["next"] = value, ["_id"] = "id", ["after"] = level % 2 == 0 ? BsonValue.Null : new BsonArray { 1 } };
            }

            var document = new BsonDocument { ["Value"] = value };
            byte[] expected = null;
            string json = null;
            NestedDocuments.RunWithStack(64 * 1024, () =>
            {
                expected = BsonSerializer.Serialize(document);
                json = document.ToString();
            });

            void Verify()
            {
                BsonSerializer.Serialize(document).Should().Equal(expected);
                document.ToString().Should().Be(json);
                BsonSerializer.Serialize(Read(expected, 8192, true)).Should().Equal(expected);
            }

            NestedDocuments.RunWithLowStack(Verify);
            foreach (var stack in new[] { 192, 256, 512, 1024 }) NestedDocuments.RunWithStack(stack, Verify);
        }

        [Fact]
        public void Ordinary_documents_work_on_a_low_stack()
        {
            NestedDocuments.RunWithLowStack(() =>
            {
                var document = NestedDocuments.Create(1, 40);
                var copy = BsonSerializer.Deserialize(BsonSerializer.Serialize(document));
                copy.CompareTo(document).Should().Be(0);
                copy.GetHashCode().Should().Be(document.GetHashCode());
                copy.ToString().Should().Be(document.ToString());
            });
        }

        [Theory]
        [InlineData(1)]
        [InlineData(7)]
        [InlineData(8192)]
        public void Every_value_type_reads_the_same_below_the_limit_as_above_it(int segment)
        {
            var values = AllTypes();
            var document = new BsonDocument { ["_id"] = 1, ["Value"] = values, ["after"] = "tail" };
            for (var i = 0; i < Limit + 50; i++) document = new BsonDocument { ["before"] = i, ["Value"] = document, ["after"] = new BsonArray { i } };

            foreach (var utc in new[] { false, true })
            {
                var direct = BsonSerializer.Deserialize(BsonSerializer.Serialize(values), utc);
                var read = Read(BsonSerializer.Serialize(document), segment, utc);

                for (var i = Limit + 49; i >= 0; i--)
                {
                    read.Keys.Should().Equal("before", "Value", "after");
                    read["before"].AsInt32.Should().Be(i);
                    read["after"].AsArray.Single().AsInt32.Should().Be(i);
                    read = read["Value"].AsDocument;
                }

                read["after"].AsString.Should().Be("tail");
                var actual = read["Value"].AsDocument;
                actual.ToString().Should().Be(direct.ToString());
                actual.Keys.Should().Equal(direct.Keys);
                foreach (var key in direct.Keys) actual[key].Type.Should().Be(direct[key].Type);
                actual["date"].AsDateTime.Kind.Should().Be(utc ? DateTimeKind.Utc : DateTimeKind.Local);
            }
        }

        // The container that crosses the limit is an array here, a document above.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Dates_below_deep_arrays_keep_the_requested_kind(bool utc)
        {
            BsonValue value = new BsonArray { new DateTime(2024, 2, 29, 1, 2, 3, DateTimeKind.Utc) };
            for (var i = 0; i < Limit + 50; i++) value = new BsonArray { value };
            value = Read(BsonSerializer.Serialize(new BsonDocument { ["Value"] = value }), 8192, utc)["Value"];
            while (value.IsArray) value = value[0];
            value.AsDateTime.Kind.Should().Be(utc ? DateTimeKind.Utc : DateTimeKind.Local);
            value.AsDateTime.ToUniversalTime().Should().Be(new DateTime(2024, 2, 29, 1, 2, 3, DateTimeKind.Utc));
        }

        [Fact]
        public void Skipping_a_deep_container_ends_at_its_last_byte()
        {
            foreach (var array in new[] { false, true })
            {
                var bytes = Encode(5000, array);
                using var reader = new BufferReader(bytes) { AllowDeeperNesting = true };
                var document = reader.ReadDocument(new HashSet<string> { "after" }).GetValue();
                document.Keys.Should().Equal("after");
                document["after"].AsInt32.Should().Be(7);
                reader.Position.Should().Be(bytes.Length);
            }
        }

        // 8 MB with one container per eight bytes. Only MAX_DOCUMENT_SIZE bounds the depth of a stored document.
        [Fact]
        public void Depth_is_bounded_by_the_document_size_only()
        {
            NestedDocuments.RunWithStack(256, () =>
            {
                var bytes = Encode(1_000_000, false);
                using (var reader = new BufferReader(bytes) { AllowDeeperNesting = true })
                {
                    var depth = 0;
                    for (BsonValue value = reader.ReadDocument().GetValue()["x"]; value.IsDocument; value = value["x"]) depth++;
                    depth.Should().Be(1_000_000);
                }
                using (var reader = new BufferReader(bytes) { AllowDeeperNesting = true })
                {
                    reader.ReadDocument(new HashSet<string> { "after" }).GetValue()["after"].AsInt32.Should().Be(7);
                }
            });
        }

        [Theory]
        [InlineData("length beyond parent")]
        [InlineData("negative length")]
        [InlineData("length too short")]
        [InlineData("terminator")]
        [InlineData("unknown type")]
        [InlineData("scalar beyond parent")]
        public void Damage_below_the_limit_is_reported(string damage)
        {
            foreach (var array in new[] { false, true })
            foreach (var fields in new[] { null, new HashSet<string> { "after" } })
            {
                const int depth = 1000;
                const int damaged = 600;
                var bytes = Encode(depth, array);
                var start = damaged * 7; // each container: length, type, one-character name
                switch (damage)
                {
                    case "length beyond parent": BitConverter.GetBytes(BitConverter.ToInt32(bytes, start) + 1).CopyTo(bytes, start); break;
                    case "negative length": BitConverter.GetBytes(-1).CopyTo(bytes, start); break;
                    case "length too short": BitConverter.GetBytes(4).CopyTo(bytes, start); break;
                    case "terminator": bytes[start + BitConverter.ToInt32(bytes, start) - 1] = 1; break;
                    case "unknown type": bytes[start + 4] = 0x33; break;
                    case "scalar beyond parent":
                        // a deep container whose last element, an int32, ends one byte after it
                        bytes = Encode(depth, array, scalarLeaf: true);
                        BitConverter.GetBytes(BitConverter.ToInt32(bytes, depth * 7) - 1).CopyTo(bytes, depth * 7);
                        break;
                }

                using var reader = new BufferReader(bytes) { AllowDeeperNesting = true };
                Action read = () => reader.ReadDocument(fields).GetValue();
                if (damage == "unknown type") read.Should().Throw<NotSupportedException>();
                else read.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE);
            }
        }

        private static BsonDocument AllTypes() => new BsonDocument
        {
            ["double"] = -0.1, ["string"] = "ä\0b", ["empty"] = "", ["document"] = new BsonDocument(), ["array"] = new BsonArray(),
            ["binary"] = new byte[] { 1, 2, 3 }, ["guid"] = Guid.NewGuid(), ["objectId"] = ObjectId.NewObjectId(), ["true"] = true,
            ["false"] = false, ["date"] = new DateTime(2024, 2, 29, 1, 2, 3, DateTimeKind.Utc), ["minDate"] = DateTime.MinValue,
            ["maxDate"] = DateTime.MaxValue, ["null"] = BsonValue.Null, ["int"] = int.MinValue, ["long"] = long.MaxValue,
            ["decimal"] = 1.10m, ["min"] = BsonValue.MinValue, ["max"] = BsonValue.MaxValue,
            ["vector"] = new BsonVector(new[] { 1f, float.NaN }), ["items"] = new BsonArray { 1, "two", new BsonArray { 3 }, BsonValue.Null },
        };

        private static BsonDocument Read(byte[] bytes, int segment, bool utc)
        {
            var slices = Enumerable.Range(0, (bytes.Length + segment - 1) / segment)
                .Select(i => new BufferSlice(bytes, i * segment, Math.Min(segment, bytes.Length - i * segment)));
            using var reader = new BufferReader(slices, utc) { AllowDeeperNesting = true };
            return reader.ReadDocument().GetValue();
        }

        /// <summary>{x:{x:{...}},after:7} written without the recursive serializer.</summary>
        internal static byte[] Encode(int depth, bool array, bool scalarLeaf = false)
        {
            const int tail = 11; // type, "after\0", int32
            var leaf = scalarLeaf ? 7 : 0; // type, "x\0", int32
            var bytes = new byte[depth * 8 + 5 + leaf + tail]; // depth containers around an empty one or one with a number
            var position = 0;
            var type = (byte)(array ? 0x04 : 0x03);

            for (var level = 0; level < depth; level++)
            {
                // everything after this position except the terminators of the parents, and the root's last field
                var length = bytes.Length - position - level - (level == 0 ? 0 : tail);
                BitConverter.GetBytes(length).CopyTo(bytes, position);
                bytes[position + 4] = type;
                bytes[position + 5] = (byte)'x';
                position += 7;
            }

            bytes[position] = (byte)(5 + leaf); // the innermost container
            if (scalarLeaf)
            {
                bytes[position + 4] = 0x10;
                bytes[position + 5] = (byte)'x';
            }
            position += 5 + leaf + depth - 1;
            bytes[position++] = 0x10;
            foreach (var c in "after") bytes[position++] = (byte)c;
            position++;
            bytes[position] = 7;
            return bytes;
        }
    }
}
