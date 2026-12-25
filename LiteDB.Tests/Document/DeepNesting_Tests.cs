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
                    // twice: the first refusal must leave no state behind on the thread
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

        [Theory]
        [InlineData(4)]
        [InlineData(200)]
        [InlineData(700)]
        public void Mapping_error_below_many_entities_names_the_whole_path(int containers)
        {
            NestedDocuments.RunWithStack(1024, () =>
            {
                var document = NestedDocuments.Create(1, containers);
                var leaf = document["Value"];
                while (!leaf.AsDocument.ContainsKey("leaf")) leaf = leaf["next"];
                leaf["leaf"] = new BsonDocument();

                Action map = () => new BsonMapper().Deserialize<Node>(document["Value"]);
                map.Should().Throw<LiteException>().WithMessage("*'Node.next (x" + (containers - 2) + ") > Node.leaf'*");
            });
        }

        // The runtime reports a low stack here from the start.
        [Fact]
        public void Ordinary_documents_work_on_a_thread_with_a_small_stack()
        {
            NestedDocuments.RunWithStack(128, () =>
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
            var values = new BsonDocument
            {
                ["double"] = -0.1, ["string"] = "ä\0b", ["empty"] = "", ["document"] = new BsonDocument(), ["array"] = new BsonArray(),
                ["binary"] = new byte[] { 1, 2, 3 }, ["guid"] = Guid.NewGuid(), ["objectId"] = ObjectId.NewObjectId(), ["true"] = true,
                ["false"] = false, ["date"] = new DateTime(2024, 2, 29, 1, 2, 3, DateTimeKind.Utc), ["minDate"] = DateTime.MinValue,
                ["maxDate"] = DateTime.MaxValue, ["null"] = BsonValue.Null, ["int"] = int.MinValue, ["long"] = long.MaxValue,
                ["decimal"] = 1.10m, ["min"] = BsonValue.MinValue, ["max"] = BsonValue.MaxValue,
                ["vector"] = new BsonVector(new[] { 1f, float.NaN }), ["items"] = new BsonArray { 1, "two", new BsonArray { 3 }, BsonValue.Null },
            };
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

        // The largest document a file can hold, one container per seven or eight bytes.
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
                }

                using var reader = new BufferReader(bytes) { AllowDeeperNesting = true };
                Action read = () => reader.ReadDocument(fields).GetValue();
                read.Should().Throw<Exception>().Which.Should().Match(x => x is LiteException || x is NotSupportedException);
            }
        }

        private static BsonDocument Read(byte[] bytes, int segment, bool utc)
        {
            var slices = Enumerable.Range(0, (bytes.Length + segment - 1) / segment)
                .Select(i => new BufferSlice(bytes, i * segment, Math.Min(segment, bytes.Length - i * segment)));
            using var reader = new BufferReader(slices, utc) { AllowDeeperNesting = true };
            return reader.ReadDocument().GetValue();
        }

        /// <summary>{x:{x:{...}},after:7} written without the recursive serializer.</summary>
        private static byte[] Encode(int depth, bool array)
        {
            const int tail = 11; // type, "after\0", int32
            var bytes = new byte[depth * 8 + 5 + tail]; // depth containers around an empty one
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

            bytes[position] = 5; // the innermost, empty container
            position += 5 + depth - 1;
            bytes[position++] = 0x10;
            foreach (var c in "after") bytes[position++] = (byte)c;
            position++;
            bytes[position] = 7;
            return bytes;
        }
    }
}
