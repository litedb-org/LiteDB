using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Internals
{
    public class IndexWalkModel_Tests
    {
        private const uint MaxItems = 400;

        private static readonly BsonValue[] Mixed = Enumerable.Range(0, 12).SelectMany(i => new BsonValue[]
        {
            i - 6, (long)i, i / 2d, i * 1.5m, "k" + i, "K" + i, "\u00e4" + i, new ObjectId(i * 0x20000000, i, (short)i, i), new Guid(i, 0, 0, new byte[8]),
            i % 2 == 0, new DateTime(2020, 1, 1 + i, 0, 0, 0, DateTimeKind.Utc), new byte[] { (byte)i }, new BsonDocument { ["a"] = i }, new BsonArray { i }, BsonValue.Null
        }).Concat(new BsonValue[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0d, new string('x', 1000), "" }).ToArray();

        private static readonly (bool Sibling, int Order, bool SkipEqual)[] Seeks =
            (from sibling in new[] { false, true } from order in new[] { Query.Ascending, Query.Descending } from skip in new[] { false, true } select (sibling, order, skip)).ToArray();

        [Theory]
        [InlineData("en-US/IgnoreCase", 1)]
        [InlineData("en-US/Ordinal", 2)]
        [InlineData("de-DE/IgnoreNonSpace", 3)]
        public void Find_returns_the_same_node_as_the_model(string name, int seed)
        {
            var collation = new Collation(name);
            var random = new Random(seed);
            using var walk = new IndexWalkFixture(Mixed.OrderBy(_ => random.Next()), unique: false, collation: collation, maxItems: MaxItems);
            var model = new IndexWalkModel(walk.Snapshot, collation, MaxItems);
            var probes = Mixed.Concat(new BsonValue[] { BsonValue.MinValue, BsonValue.MaxValue, 100, -100L, "k", "zz", new BsonVector(new[] { 1f }) });
            var found = 0;

            foreach (var probe in probes)
            {
                foreach (var seek in Seeks)
                {
                    var expected = model.Find(walk.Index, probe, seek.Sibling, seek.Order, seek.SkipEqual);
                    var actual = walk.Find(probe, seek.Sibling, seek.Order, seek.SkipEqual);

                    IndexWalkModel.Describe(actual).Should().Be(expected?.ToString() ?? "null", "{0} {1}", probe, seek);
                    if (actual != null) found++;
                }
            }

            found.Should().BeGreaterThan(500);
            foreach (var order in new[] { Query.Ascending, Query.Descending })
            {
                var keys = walk.All(order).Select(x => x.Key).ToArray();
                keys.Should().HaveCount(Mixed.Length);
                for (var i = 1; i < keys.Length; i++) (keys[i - 1].CompareTo(keys[i], collation) * order).Should().BeLessOrEqualTo(0);
            }
        }

        [Theory]
        [InlineData(11)]
        [InlineData(12)]
        [InlineData(13)]
        [InlineData(14)]
        public void Find_on_damaged_pages_ends_like_the_model(int seed)
        {
            var random = new Random(seed);
            var collation = new Collation("en-US/IgnoreCase");
            using var walk = new IndexWalkFixture(Mixed, unique: false, collation: collation, maxItems: MaxItems);
            var model = new IndexWalkModel(walk.Snapshot, collation, MaxItems);
            var nodes = walk.All().Select(x => x.Position).Concat(new[] { walk.Index.Head, walk.Index.Tail }).ToArray();
            var outcomes = new Dictionary<string, int>();
            var stricter = 0;

            for (var i = 0; i < 4000; i++)
            {
                var target = nodes[random.Next(nodes.Length)];
                var node = model.GetNode(target);
                var buffer = walk.Page(target).Buffer;
                var levels = buffer.ReadByte(walk.Offset(target) + 1);
                var key = walk.Offset(target) + 12 + levels * 10;
                // damage the footer, the levels, a link, the key type or the key content
                var (offset, bytes) = random.Next(6) switch
                {
                    0 => (BasePage.CalcLengthAddr(target.Index) + random.Next(2) * 2, BitConverter.GetBytes((ushort)random.Next(0, 9000))),
                    1 => (walk.Offset(target) + 1, new[] { (byte)(random.Next(3) == 0 ? random.Next(256) : random.Next(4)) }),
                    2 => (walk.Offset(target) + 12 + random.Next(levels * 2) * 5, Link(nodes[random.Next(nodes.Length)])),
                    3 => (walk.Offset(target) + 12 + random.Next(levels * 2) * 5, Link(new PageAddress(random.Next(2) == 0 ? uint.MaxValue : (uint)random.Next(8), (byte)random.Next(256)))),
                    4 => (key, new[] { (byte)random.Next(random.Next(2) == 0 ? 16 : 256) }),
                    _ => (key + 1 + random.Next(16), new[] { (byte)random.Next(256) })
                };
                var original = new byte[bytes.Length];
                Buffer.BlockCopy(buffer.Array, buffer.Offset + offset, original, 0, original.Length);
                buffer.Write(bytes, offset);

                // seek the damaged node itself, or another key
                for (var probe = 0; probe < 4; probe++)
                {
                    var value = probe % 2 == 0 ? node.Key : Mixed[random.Next(Mixed.Length)];
                    var seek = Seeks[random.Next(Seeks.Length)];
                    var expected = IndexWalkModel.Outcome(() => model.Find(walk.Index, value, seek.Sibling, seek.Order, seek.SkipEqual)?.ToString() ?? "null");
                    var actual = IndexWalkModel.Outcome(() => IndexWalkModel.Describe(walk.Find(value, seek.Sibling, seek.Order, seek.SkipEqual)));

                    IndexWalkModel.ShouldAgree(actual, expected, $"damage {BitConverter.ToString(bytes)} at {target}+{offset}, seek {value} {seek}");
                    if (IndexWalkModel.IsError(actual) && !IndexWalkModel.IsError(expected)) stricter++;

                    var kind = expected.IndexOf("Exception: ", StringComparison.Ordinal) < 0 ? "ok" : expected.Substring(0, Math.Min(expected.Length, expected.IndexOf(": ", StringComparison.Ordinal) + 30));
                    outcomes[kind] = outcomes.TryGetValue(kind, out var count) ? count + 1 : 1;
                }

                buffer.Write(original, offset);
            }

            // the campaign must reach every kind of report
            outcomes["ok"].Should().BeGreaterThan(1000);
            stricter.Should().BeLessThan(outcomes["ok"] / 4, "most seeks that the model can answer are answered");
            foreach (var kind in new[] { "Detected loop in Find", "get only index below", "invalid segment position", "invalid segment length", "request page must be", "index key has unknown type", "index key exceeds", "IndexOutOfRangeException", "NullReferenceException", "is a Header page" })
            {
                outcomes.Keys.Should().Contain(x => x.Contains(kind), "seen: {0}", string.Join(" | ", outcomes.Keys));
            }
        }

        private static byte[] Link(PageAddress address) => BitConverter.GetBytes(address.PageID).Concat(new[] { address.Index }).ToArray();
    }
}
