using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Callers read a node after a yield, when a safepoint may have released its page.
    /// </summary>
    public class IndexNodeOwnership_Tests
    {
        public static IEnumerable<object[]> Keys() => new BsonValue[]
        {
            1, 2L, 3.5d, 4.5m, "text", new BsonDocument { ["a"] = "text" }, new BsonArray { "text", 1 }, new byte[] { 1, 2, 3 },
            new ObjectId("0102030405060708090a0b0c"), new Guid("01020304-0506-0708-090a-0b0c0d0e0f10"), true, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc)
        }.Select(x => new object[] { x });

        [Theory]
        [MemberData(nameof(Keys))]
        public void Node_keeps_its_content_when_its_page_is_overwritten(BsonValue key)
        {
            using var walk = new IndexWalkFixture(new BsonValue[] { BsonValue.Null, key, new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
            var nodes = new[] { walk.Find(key), walk.All()[1], walk.Find(BsonValue.Null, sibling: true, skipEqual: true), walk.Indexer.GetNode(walk.Find(key).Position) };
            var before = nodes.Select(IndexWalkModel.Describe).ToArray();
            var page = walk.Page(nodes[0].Position);
            var bytes = page.Buffer.ToArray();

            before.Distinct().Should().ContainSingle();
            nodes[0].Key.CompareTo(key).Should().Be(0);
            nodes[0].Prev[0].Should().Be(walk.All()[0].Position);
            nodes[0].Next[0].Should().Be(walk.All()[2].Position);

            page.Buffer.Fill(0xA5);
            try
            {
                nodes.Select(IndexWalkModel.Describe).Should().Equal(before);
            }
            finally
            {
                page.Buffer.Write(bytes, 0);
            }

            // Test builds reject any read of the page through a slice or a cursor after this.
            walk.Safepoint();
            nodes.Select(IndexWalkModel.Describe).Should().Equal(before);
            Action write = () => nodes[0].SetNextNode(PageAddress.Empty);
            write.Should().Throw<LiteException>().WithMessage("*buffer slice belongs to a cleared snapshot*");
            Action walkFrom = () => nodes[0].Cursor.ReadLink(0, Query.Ascending);
            walkFrom.Should().Throw<LiteException>().WithMessage("*buffer slice belongs to a cleared snapshot*");
        }

        [Fact]
        public void Node_that_was_added_or_linked_shows_its_current_links()
        {
            using var walk = new IndexWalkFixture(new BsonValue[] { 1, 3 });
            var added = walk.Add(2);
            var all = walk.All();

            all.Select(x => x.Key.AsInt32).Should().Equal(1, 2, 3);
            added.Position.Should().Be(all[1].Position);
            added.Prev[0].Should().Be(all[0].Position);
            added.Next[0].Should().Be(all[2].Position);

            added.SetNext(0, walk.Index.Tail);
            added.SetPrev(0, walk.Index.Head);
            added.SetNextNode(all[0].Position);
            var stored = walk.Indexer.GetNode(added.Position);
            foreach (var node in new[] { added, stored })
            {
                node.Next[0].Should().Be(walk.Index.Tail);
                node.Prev[0].Should().Be(walk.Index.Head);
                node.NextNode.Should().Be(all[0].Position);
            }
        }

        [Fact]
        public void Links_stay_reciprocal_on_every_level()
        {
            var random = new Random(5);
            using var walk = new IndexWalkFixture(Enumerable.Range(0, 600).OrderBy(_ => random.Next()).Select(x => new BsonValue(x / 3)), unique: false);

            foreach (var node in walk.All().Where(_ => random.Next(3) == 0).Select(x => x.Position).ToArray()) walk.Indexer.DeleteAll(node);

            var remaining = walk.All();
            remaining.Length.Should().BeInRange(300, 500);
            for (var level = 0; level < 32; level++)
            {
                var previous = walk.Index.Head;
                foreach (var node in remaining.Where(x => x.Levels > level))
                {
                    node.Prev[level].Should().Be(previous);
                    walk.Indexer.GetNode(previous).Next[level].Should().Be(node.Position);
                    previous = node.Position;
                }
                if (previous != walk.Index.Head) walk.Indexer.GetNode(walk.Index.Tail).Prev[level].Should().Be(previous);
            }
            Action beyond = () => _ = remaining.First(x => x.Levels == 1).Next[1];
            beyond.Should().Throw<LiteException>().WithMessage("*fewer levels*");
        }

        [Theory]
        [InlineData(Query.Ascending)]
        [InlineData(Query.Descending)]
        public void Every_scan_can_resume_after_a_safepoint(int order)
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream(), Collation = new Collation("en-US/IgnoreCase") });
            // 40 duplicates of each key, on several pages
            var random = new Random(9);
            engine.Insert("docs", Enumerable.Range(0, 1200).OrderBy(_ => random.Next()).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i % 30, ["s"] = "Key" + (i % 30).ToString("00") }), BsonAutoId.Int32);
            engine.EnsureIndex("docs", "n", "$.n", false);
            engine.EnsureIndex("docs", "s", "$.s", false);
            engine.BeginTrans();
            var snapshot = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Read, "docs", false);
            var collation = new Collation("en-US/IgnoreCase");
            var indexer = new IndexService(snapshot, collation, 100000);

            int[] Run(LiteDB.Engine.Index query)
            {
                var keys = new List<int>();
                foreach (var node in query.Execute(indexer, snapshot.CollectionPage.GetCollectionIndex(query.Name)))
                {
                    snapshot.Clear();
                    keys.Add(node.Key.IsString ? int.Parse(node.Key.AsString.Substring(3)) : node.Key.AsInt32);
                    node.DataBlock.IsEmpty.Should().BeFalse();
                }
                return keys.ToArray();
            }

            int[] Expected(Func<int, bool> where)
            {
                var keys = Enumerable.Range(0, 30).Where(where).SelectMany(x => Enumerable.Repeat(x, 40)).ToArray();
                return order == Query.Ascending ? keys : Enumerable.Reverse(keys).ToArray();
            }

            Run(new IndexEquals("n", 7)).Should().Equal(Enumerable.Repeat(7, 40));
            Run(new IndexEquals("n", 7L)).Should().Equal(Enumerable.Repeat(7, 40));
            Run(new IndexEquals("s", "KEY07")).Should().Equal(Enumerable.Repeat(7, 40));
            Run(new IndexAll("n", order)).Should().Equal(Expected(x => true));
            Run(new IndexScan("n", x => x.AsInt32 % 2 == 0, order)).Should().Equal(Expected(x => x % 2 == 0));
            Run(new IndexIn("n", new BsonArray { 3, 25, 9L }, order)).Should().Equal(Expected(x => x == 3 || x == 9 || x == 25));
            Run(new IndexNotEquals("n", 11, order)).Should().Equal(Expected(x => x != 11));
            Run(new IndexRange("n", 5, 8, true, true, order)).Should().Equal(Expected(x => x >= 5 && x <= 8));
            Run(new IndexRange("n", 5, 8.5d, false, true, order)).Should().Equal(Expected(x => x > 5 && x <= 8));
            Run(new IndexRange("n", BsonValue.MinValue, 4, true, false, order)).Should().Equal(Expected(x => x < 4));
            Run(new IndexLike("s", "key1%", order, collation)).Should().Equal(Expected(x => x >= 10 && x < 20));
            engine.Rollback();
        }
    }
}
