using System;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// Mapping deeply nested values ends with a result or an exception, never with the process (#2981).
    /// </summary>
    public class DeepMapping_Tests
    {
        private class Node { public Node next { get; set; } public bool leaf { get; set; } }

        private class ConstructedNode
        {
            public ConstructedNode(ConstructedNode next, bool leaf) { this.next = next; this.leaf = leaf; }
            public ConstructedNode next { get; }
            public bool leaf { get; }
        }

        private class Failing { public Failing next { get; set; } public int value => throw new InvalidOperationException("broken getter"); }

        private class ThrowingConstructor { public ThrowingConstructor() => throw new InvalidOperationException("broken constructor"); }

        private interface IUnknown { }

        private class CustomNode { public CustomNode Next; }

        private class Holder { public CustomNode first { get; set; } }

        [Theory]
        [InlineData(4)]
        [InlineData(200)]
        [InlineData(700)]
        public void Mapping_error_below_many_entities_names_the_whole_path(int containers)
        {
            var document = WithWrongLeaf(containers);
            NestedDocuments.RunWithStack(16 * 1024, () =>
            {
                Action map = () => new BsonMapper().Deserialize<Node>(document);
                var error = map.Should().Throw<LiteException>().WithMessage(
                    "Error deserializing 'Node.next (x" + (containers - 2) + ") > Node.leaf' from Document: *").Which;
                // copying the exception in every entity takes quadratic time
                error.Mapping.IsExtended.Should().Be(containers > 100);
            });
        }

        // Throwing took up to 48 KB on Windows. A second throw from the catch block starts below the first one and ended the process there.
        [Theory]
        [InlineData("deserialize")]
        [InlineData("serialize")]
        [InlineData("constructor")]
        [InlineData("abstract type")]
        [InlineData("entity mapping")]
        public void Mapping_error_reuses_the_stack_of_the_original_error(string error)
        {
            NestedDocuments.RunWithStack(1024, () =>
            {
                var mapper = new BsonMapper();
                var unmapped = new BsonMapper { ResolveMember = (_, _, _) => throw new InvalidOperationException("no member") };
                Action map = error switch
                {
                    "deserialize" => () => mapper.Deserialize<Node>(WithWrongLeaf(3)),
                    "serialize" => () => mapper.ToDocument(new Failing()),
                    "constructor" => () => mapper.Deserialize<ThrowingConstructor>(new BsonDocument()),
                    "abstract type" => () => mapper.Deserialize<IUnknown>(new BsonDocument()),
                    _ => () => unmapped.Deserialize<Node>(new BsonDocument())
                };
                Assert.Throws<LiteException>(map);

                NestedDocuments.StackBelowFirstThrow(() => Assert.Throws<LiteException>(map)).Should().BeLessThan(NestedDocuments.StackOfRethrows(1024));
            });
        }

        // The error is most dangerous just above the depth that is refused for lack of stack: every depth there is tried.
        [Theory]
        [InlineData(typeof(Node))]
        [InlineData(typeof(ConstructedNode))]
        public void Mapping_error_is_reported_at_every_depth_up_to_the_stack_limit(Type type)
        {
            NestedDocuments.RunAboveLowStack(256, () =>
            {
                var mapper = new BsonMapper();
                var edge = 0;
                for (var pass = 0; pass < 2; pass++)
                {
                    var refused = 0;
                    for (var containers = Math.Max(20, edge - 60); refused < 5; containers++)
                    {
                        var document = WithWrongLeaf(containers);
                        var error = Assert.Throws<LiteException>(() => mapper.Deserialize(type, document));
                        if (error.ErrorCode == LiteException.DOCUMENT_MAX_DEPTH) refused++;
                        else
                        {
                            error.ErrorCode.Should().Be(LiteException.MAPPING_ERROR);
                            error.Message.Should().Contain(type.Name + ".next (x" + (containers - 2) + ")").And.Contain("' from Document: ");
                        }
                        if (refused == 1) edge = containers;
                    }
                }
                edge.Should().BeGreaterThan(60);
            });
        }

        [Theory]
        [InlineData(100)]
        [InlineData(256)]
        [InlineData(int.MaxValue)]
        public void Serializing_a_circular_object_refuses_at_any_maximum_depth(int maxDepth)
        {
            NestedDocuments.RunWithStack(1024, () =>
            {
                var node = new Node();
                node.next = node;
                Action map = () => new BsonMapper { MaxDepth = maxDepth }.ToDocument(node);
                map.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
            });
        }

        [Fact]
        public void Serialization_error_below_many_entities_names_the_whole_path()
        {
            NestedDocuments.RunWithStack(16 * 1024, () =>
            {
                var node = new Failing();
                for (var i = 0; i < 300; i++) node = new Failing { next = node };
                Action map = () => new BsonMapper { MaxDepth = 1000 }.ToDocument(node);
                var error = map.Should().Throw<LiteException>().Which;
                error.Message.Should().StartWith("Error serializing 'Failing.next (x300) > Failing.value': broken getter.");
                error.InnerException.Should().BeOfType<InvalidOperationException>();
            });
        }

        [Fact]
        public void Custom_deserializer_that_calls_the_mapper_is_refused_as_well()
        {
            var mapper = new BsonMapper();
            mapper.RegisterType(_ => BsonValue.Null, value => new CustomNode { Next = mapper.Deserialize<CustomNode>(value["next"]) });

            NestedDocuments.RunWithStack(1024, () =>
            {
                Action map = () => mapper.Deserialize<CustomNode>(NestedDocuments.Create(1, 100_000)["Value"]);
                map.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);

                var depth = 0;
                for (var node = mapper.Deserialize<CustomNode>(NestedDocuments.Create(1, 201)["Value"]); node != null; node = node.Next) depth++;
                depth.Should().Be(200);
            });
        }

        [Fact]
        public void Custom_serializer_that_calls_the_mapper_is_refused_as_well()
        {
            var mapper = new BsonMapper();
            mapper.RegisterType<CustomNode>(node => new BsonDocument { ["next"] = mapper.Serialize(node.Next) }, _ => null);
            var circular = new CustomNode();
            circular.Next = circular;

            NestedDocuments.RunWithStack(1024, () =>
            {
                Action map = () => mapper.Serialize(circular);
                map.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
            });
        }

        // Each switch between reading and writing starts a new member path, and none may hold the stack of its throw for long.
        [Fact]
        public void Error_below_callbacks_that_switch_direction_is_reported()
        {
            NestedDocuments.RunAboveLowStack(256, () =>
            {
                var mapper = new BsonMapper();
                var left = 0;
                mapper.RegisterType<CustomNode>(
                    _ => { mapper.Deserialize<Holder>(new BsonDocument { ["first"] = 1 }); return 1; },
                    _ => { if (left-- == 0) throw new InvalidOperationException("bottom"); mapper.ToDocument(new Holder { first = new CustomNode() }); return null; });

                for (var switches = 0; switches < 200; switches += 5)
                {
                    left = switches;
                    var error = Assert.Throws<LiteException>(() => mapper.Deserialize<Holder>(new BsonDocument { ["first"] = 1 }));
                    error.ErrorCode.Should().BeOneOf(LiteException.MAPPING_ERROR, LiteException.DOCUMENT_MAX_DEPTH);
                }
            });
        }

        // Like a registered callback, the hook may map the values itself.
        [Fact]
        public void Deserialization_hook_that_calls_the_mapper_is_refused_as_well()
        {
            var mapper = new BsonMapper();
            mapper.OnDeserialization = (sender, type, value) =>
            {
                if (value.IsDocument && value.AsDocument.TryGetValue("next", out var next)) sender.Deserialize(type, next);
                return null;
            };

            NestedDocuments.RunWithStack(1024, () =>
            {
                Action map = () => mapper.Deserialize<Node>(NestedDocuments.Create(1, 100_000)["Value"]);
                map.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
            });
        }

        // A guard left behind would refuse the next documents where the stack is low.
        [Fact]
        public void Deserialization_hook_leaves_the_guard_as_it_was()
        {
            var calls = 0;
            var mapper = new BsonMapper { OnDeserialization = (_, _, _) => { calls++; return null; } };
            mapper.Deserialize<Node>(NestedDocuments.Create(1, 3));

            NestedDocuments.RunWithLowStack(() =>
            {
                calls = 0;
                mapper.Deserialize<Node>(NestedDocuments.Create(1, 3));
                calls.Should().BeGreaterThan(0);
                NestingGuard.Enter().Should().BeTrue();
                NestingGuard.Exit();
            });
        }

        [Fact]
        public void Deserialization_hook_still_sees_a_missing_value()
        {
            var mapper = new BsonMapper { OnDeserialization = (_, _, value) => value is null ? new BsonValue(7) : null };
            mapper.Deserialize(typeof(int), null).Should().Be(7);
        }

        // Outer members go into a new exception, so one that a callback keeps does not change behind its back.
        [Fact]
        public void Failure_kept_by_a_callback_is_not_modified()
        {
            var inner = new BsonMapper();
            var kept = Assert.Throws<LiteException>(() => inner.Deserialize<Node>(new BsonDocument { ["leaf"] = new BsonDocument() }));
            var text = kept.Message;
            var mapper = new BsonMapper();
            mapper.RegisterType<CustomNode>(_ => BsonValue.Null, _ => throw kept);

            for (var i = 0; i < 2; i++)
            {
                var error = Assert.Throws<LiteException>(() => mapper.Deserialize<Holder>(new BsonDocument { ["first"] = 1 }));
                error.Message.Should().Contain("'Holder.first > Node.leaf'");
                kept.Message.Should().Be(text);
            }
        }

        private class MappingConstructor
        {
            [ThreadStatic] public static Action Map;
            public MappingConstructor() => Map();
        }

        // The constructor exists, so a refusal inside it must not be reported as a missing one.
        [Fact]
        public void Refusal_inside_a_constructor_is_not_reported_as_a_constructor_error()
        {
            NestedDocuments.RunWithStack(1024, () =>
            {
                var inner = new BsonMapper();
                var deep = NestedDocuments.Create(1, 100_000)["Value"];
                MappingConstructor.Map = () => inner.Deserialize<Node>(deep);

                // the first call creates the constructor delegate, the second one finds it in the cache
                for (var i = 0; i < 2; i++)
                {
                    Action map = () => Reflection.CreateInstance(typeof(MappingConstructor));
                    map.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
                }

                MappingConstructor.Map = () => throw new InvalidOperationException("broken");
                Action broken = () => Reflection.CreateInstance(typeof(MappingConstructor));
                broken.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_CTOR);
            });
        }

        private static BsonValue WithWrongLeaf(int containers)
        {
            var document = NestedDocuments.Create(1, containers);
            var leaf = document["Value"];
            while (!leaf.AsDocument.ContainsKey("leaf")) leaf = leaf["next"];
            leaf["leaf"] = new BsonDocument();
            return document["Value"];
        }
    }
}
