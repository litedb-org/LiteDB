using System;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Every damage the index walk reported when it created a node per visited position is still reported, with the
    /// same error. These tests also pass on that version.
    /// </summary>
    public class IndexWalkCorruption_Tests
    {
        private const int Levels = 1;
        private const int FirstNext = 17;
        private const int FirstPrev = 12;

        private static IndexWalkFixture Open(uint maxItems = 5000) =>
            new IndexWalkFixture(Enumerable.Range(1, 40).Select(x => new BsonValue(x * 10)), maxItems: maxItems);

        private static byte[] Bytes(uint pageID, byte index) => BitConverter.GetBytes(pageID).Concat(new[] { index }).ToArray();

        private static byte[] Bytes(PageAddress address) => Bytes(address.PageID, address.Index);

        private static int KeyOffset(IndexNode node) => 12 + node.Levels * 10;

        private static void Fails<T>(Action action, string message = "*") where T : Exception =>
            action.Should().Throw<T>().Which.GetType().Should().Be(typeof(T), message);

        private static void FailsState(Action action, string message) =>
            action.Should().Throw<LiteException>().WithMessage(message).Which.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE);

        private static IndexNode First(IndexWalkFixture walk) => walk.All()[0];

        [Fact]
        public void Cycle_is_reported_by_find_add_and_scan()
        {
            using var walk = Open(maxItems: 200);
            var last = walk.All().Last();
            walk.Damage(last.Position, FirstNext, Bytes(last.Position));

            FailsState(() => walk.Find(100000, sibling: true), "*Detected loop in Find(walk, 100000)*");
            FailsState(() => walk.Add(100000), "*Detected loop in AddNode(*:*)*");
            FailsState(() => walk.All(), "*Detected loop in FindAll(walk)*");
        }

        [Fact]
        public void Descending_cycle_is_reported()
        {
            using var walk = Open(maxItems: 200);
            var first = First(walk);
            walk.Damage(first.Position, FirstPrev, Bytes(first.Position));

            FailsState(() => walk.Find(-5, sibling: true, order: Query.Descending), "*Detected loop in Find(walk, -5)*");
            FailsState(() => walk.All(Query.Descending), "*Detected loop in FindAll(walk)*");
        }

        [Theory]
        [InlineData("page", "*request page must be less or equals lastest page in data file*")]
        [InlineData("slot", "*get only index below highest index*")]
        [InlineData("deleted", "*invalid segment position in index footer: PageID: * : Index (* Items)/*")]
        public void Link_to_a_missing_node_is_reported(string link, string message)
        {
            using var walk = Open();
            var nodes = walk.All();
            var target = link == "page" ? Bytes(9999, 0) : link == "slot" ? Bytes(walk.Index.Head.PageID, 254) : null;

            if (target == null)
            {
                target = Bytes(nodes[20].Position);
                walk.Page(nodes[20].Position).DeleteIndexNode(nodes[20].Position.Index);
            }
            for (var level = 0; level < 32; level++) walk.Damage(walk.Index.Head, FirstNext + level * 10, target);
            for (var level = 0; level < 32; level++) walk.Damage(walk.Index.Tail, FirstPrev + level * 10, target);

            FailsState(() => walk.Find(200), message);
            FailsState(() => walk.Find(200, order: Query.Descending), message);
            FailsState(() => walk.All(), message);
            // A new node takes the deleted slot, so that link is valid again while it is added.
            if (link != "deleted") FailsState(() => walk.Add(205), message);
        }

        [Fact]
        public void Damaged_segment_length_is_reported()
        {
            using var walk = Open();
            var first = First(walk);
            walk.Page(first.Position).Buffer.Write((ushort)0, BasePage.CalcLengthAddr(first.Position.Index));

            FailsState(() => walk.Find(5, sibling: true), "*invalid segment length in index footer: PageID: * : Index (* Items)/*");
            FailsState(() => walk.Add(5), "*invalid segment length in index footer: PageID: * : Index (* Items)/*");
        }

        [Fact]
        public void Partly_empty_link_fails_like_a_missing_node()
        {
            using var walk = Open();
            for (var level = 0; level < 32; level++) walk.Damage(walk.Index.Head, FirstNext + level * 10, Bytes(uint.MaxValue, 3));

            Fails<NullReferenceException>(() => walk.Find(10));
            Fails<NullReferenceException>(() => walk.Add(5));
            Fails<NullReferenceException>(() => walk.All());
        }

        [Fact]
        public void Upper_link_to_a_node_without_that_level_is_reported()
        {
            using var walk = Open();
            var low = walk.WithLevels(1);
            walk.Damage(walk.Index.Head, FirstNext + 31 * 10, Bytes(low.Position));

            // The walk passes the low node on level 31 and then needs its missing link.
            Fails<IndexOutOfRangeException>(() => walk.Find(100000));
            Fails<IndexOutOfRangeException>(() => walk.Add(100000));
        }

        [Fact]
        public void Node_without_levels_is_reported()
        {
            using var walk = Open();
            var key = new[] { (byte)BsonType.Int32 }.Concat(BitConverter.GetBytes(10)).ToArray();
            var first = First(walk);
            walk.Damage(first.Position, Levels, 0);
            walk.Damage(first.Position, 12, key);
            for (var level = 0; level < 32; level++) walk.Damage(walk.Index.Head, FirstNext + level * 10, Bytes(first.Position));

            Fails<IndexOutOfRangeException>(() => walk.Find(10000));
            Fails<IndexOutOfRangeException>(() => walk.Add(10000));
            Fails<IndexOutOfRangeException>(() => walk.All());
        }

        [Theory]
        [InlineData(50)]
        [InlineData(100)]
        [InlineData(15)]
        public void Unknown_key_type_is_reported(byte type)
        {
            using var walk = Open();
            var first = First(walk);
            walk.Damage(first.Position, KeyOffset(first), type);

            Fails<NotImplementedException>(() => walk.Find(5, sibling: true));
            Fails<NotImplementedException>(() => walk.Add(5));
            Fails<NotImplementedException>(() => walk.All());
        }

        [Fact]
        public void Damaged_decimal_key_is_reported()
        {
            using var walk = new IndexWalkFixture(new BsonValue[] { 1m, 2m });
            var first = First(walk);
            walk.Damage(first.Position, KeyOffset(first) + 13, 255, 255, 255, 255);

            Fails<ArgumentException>(() => walk.Find(1m));
            // A larger key could pass the damaged node on a higher level without reading it.
            Fails<ArgumentException>(() => walk.Add(0m));
        }

        [Fact]
        public void Damaged_sentinel_key_is_reported_even_where_it_is_not_compared()
        {
            using var walk = Open();
            walk.Damage(walk.Index.Head, 12 + 32 * 10, 50);
            Fails<NotImplementedException>(() => walk.Find(10));
            Fails<NotImplementedException>(() => walk.Add(5));

            walk.Damage(walk.Index.Head, 12 + 32 * 10, (byte)BsonType.MinValue);
            walk.Damage(walk.Index.Tail, 12 + 32 * 10, 50);
            // Adding after every key compares nothing with the tail, but links it.
            Fails<NotImplementedException>(() => walk.Add(5000));
            Fails<NotImplementedException>(() => walk.Find(10, order: Query.Descending));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Delete_reports_a_damaged_neighbour(bool next)
        {
            using var walk = Open();
            var nodes = walk.All();
            var neighbour = nodes[next ? 11 : 9];
            walk.Damage(neighbour.Position, KeyOffset(neighbour), 50);

            Fails<NotImplementedException>(() => Delete(walk, nodes[10]));
        }

        [Fact]
        public void Delete_reports_a_neighbour_without_the_level()
        {
            using var walk = Open();
            var high = walk.WithLevels(3);
            var low = walk.WithLevels(1);
            walk.Damage(high.Position, FirstNext + 2 * 10, Bytes(low.Position));
            FailsState(() => Delete(walk, high), "*out of index in level*");

            walk.Damage(high.Position, FirstNext + 2 * 10, Bytes(walk.Index.Tail));
            walk.Damage(high.Position, FirstNext + 1 * 10, Bytes(low.Position));
            Fails<IndexOutOfRangeException>(() => Delete(walk, high));
        }

        [Fact]
        public void Delete_skips_an_empty_neighbour()
        {
            using var walk = Open();
            var nodes = walk.All();
            for (var level = 0; level < nodes[10].Levels; level++) walk.Damage(nodes[10].Position, FirstNext + level * 10, Bytes(uint.MaxValue, 255));

            Delete(walk, nodes[10]);
            walk.All().Select(x => x.Key.AsInt32).Should().Equal(Enumerable.Range(1, 10).Select(x => x * 10));
        }

        private static void Delete(IndexWalkFixture walk, IndexNode node)
        {
            // DeleteAll starts at the first node of a document: this node has no other.
            walk.Indexer.DeleteAll(node.Position);
        }
    }
}
