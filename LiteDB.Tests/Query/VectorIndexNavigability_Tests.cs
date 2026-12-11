using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    // Two-dimensional cosine vectors lie on a ring. A reciprocal, connected
    // level-zero graph can still hide vectors there: once the only short link
    // across an arc is gone, the rest of the ring is a detour the best-first
    // search abandons as soon as its 32 results are all closer to the target.
    public partial class VectorIndex_Tests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Removing_the_only_short_link_keeps_former_neighbours_searchable(bool update)
        {
            using var db = new LiteDatabase(":memory:");
            // Seventy-two vectors five degrees apart, each linked two steps either
            // way. Only id 1 (0 degrees) connects ids 72 and 2 across its position.
            var links = RingLinks(Enumerable.Range(1, 72).ToArray(), closed: true);
            links[72].Remove(2);
            links[2].Remove(72);
            var docs = BuildRing(db, Enumerable.Range(1, 72).ToDictionary(id => id, id => 5d * (id - 1)), links, root: 19);
            HiddenVectors(docs).Should().BeEmpty("the installed ring is searchable while id 1 bridges it");

            // A single-level replacement keeps the entry point where it is.
            if (update) WithSingleLevel(() => docs.Update(new VectorDocument { Id = 1, Embedding = RingVector(182.5) }).Should().BeTrue());
            else docs.Delete(1).Should().BeTrue();

            AssertRepairDeferred(db, false);
            AssertConnectivity(db, update ? 72 : 71);
            // Before the fix the survivors stayed connected the long way round and
            // ids 69..72 were never returned again, not even for their own value.
            HiddenVectors(docs).Should().BeEmpty();
            NeighborIds(db, 72).Should().Contain(2, "former neighbours with no closer neighbour are linked directly");
            var target = RingVector(357);
            docs.Query().TopKNear(x => x.Embedding, target, 4).ToArray().Select(x => x.Id).Should()
                .Equal(ComputeExpectedRanking(docs.FindAll(), target, VectorDistanceMetric.Cosine, 4).Select(x => x.Id));
        }

        [Fact]
        public void A_shortcut_without_a_spare_slot_defers_repair_when_search_cannot_replace_it()
        {
            using var db = new LiteDatabase(":memory:");
            // A ring of 69 vectors at 10..350 degrees. Id 100 (0 degrees) is the
            // only link between two saturated pairs: 101/102 at 4/6 degrees and
            // 103/104 at 356/354 degrees. Each of the four has seven other neighbours.
            var ring = ScatteredIds(2, 69);
            var angles = Enumerable.Range(0, 69).ToDictionary(position => ring[position], position => 5d * (position + 2));
            var links = RingLinks(ring, closed: false);
            foreach (var extra in new Dictionary<int, double> { [100] = 0, [101] = 4, [102] = 6, [103] = 356, [104] = 354 })
            {
                angles.Add(extra.Key, extra.Value);
                links.Add(extra.Key, new List<int>());
            }
            void Link(int left, int right)
            {
                links[left].Add(right);
                links[right].Add(left);
            }
            foreach (var near in new[] { 101, 102, 103, 104 }) Link(100, near);
            for (var i = 0; i < 7; i++)
            {
                Link(101, ring[i]);
                Link(102, ring[i]);
                Link(103, ring[68 - i]);
                Link(104, ring[68 - i]);
            }
            var docs = BuildRing(db, angles, links, root: ring[16]);
            HiddenVectors(docs).Should().BeEmpty();

            // The freed slots go to the closest owed pairs (101-102, 103-104). The
            // links across the arc have no slot left and no route the search finds.
            docs.Delete(100).Should().BeTrue();

            AssertRepairDeferred(db, true);
            docs.Count().Should().Be(73);
            docs.Query().TopKNear(x => x.Embedding, RingVector(356), 1).GetPlan()["index"]["mode"].AsString.Should()
                .Be("VECTOR EXACT SCAN (REPAIR DEFERRED)");
            HiddenVectors(docs).Should().BeEmpty("a deferred index answers from documents");

            // Seventy-four vectors fit the bounded reconciliation of the next write.
            WithSingleLevel(() => docs.Insert(new VectorDocument { Id = 200, Embedding = RingVector(180.5) }));
            AssertRepairDeferred(db, false);
            AssertConnectivity(db, 74);
            HiddenVectors(docs).Should().BeEmpty();
        }

        [Fact]
        public void An_existing_graph_with_hidden_vectors_stays_readable_until_Rebuild_repairs_it()
        {
            using var file = new TempFile();
            var ids = ScatteredIds(1, 71);
            var angles = Enumerable.Range(0, 71).ToDictionary(position => ids[position], position => 5d * (position + 1));
            using (var db = new LiteDatabase(file.Filename))
            {
                // What deletion left behind before shortcuts existed: 71 vectors at
                // 5..355 degrees, linked along the ring but not across 0 degrees.
                var docs = BuildRing(db, angles, RingLinks(ids, closed: false), root: ids[17]);
                db.Checkpoint();
                AssertRepairDeferred(db, false);
                AssertConnectivity(db, 71);
                // Opening and querying neither repairs nor flags such a graph.
                var hidden = HiddenVectors(docs);
                hidden.Should().NotBeEmpty().And.OnlyContain(id => angles[id] > 300, "only the far side of the missing link is hidden");
                docs.Query().WhereNear(x => x.Embedding, RingVector(355), double.MaxValue).ToArray().Select(x => x.Id)
                    .Should().BeEquivalentTo(ids, "complete evaluation does not depend on the graph");
                // Ordinary writes elsewhere keep working and do not hide more.
                docs.Delete(ids[39]).Should().BeTrue();
                WithSingleLevel(() => docs.Insert(new VectorDocument { Id = ids[39], Embedding = RingVector(200) }));
                AssertRepairDeferred(db, false);
                HiddenVectors(docs).Should().BeSubsetOf(hidden);
            }
            using (var db = new LiteDatabase(file.Filename))
            {
                var docs = db.GetCollection<VectorDocument>("docs");
                HiddenVectors(docs).Should().NotBeEmpty("reopening does not repair the graph");
                WithSingleLevel(() => db.Rebuild());
                docs = db.GetCollection<VectorDocument>("docs");
                AssertConnectivity(db, 71);
                HiddenVectors(docs).Should().BeEmpty("Rebuild regenerates the graph from documents");
            }
        }

        private static float[] RingVector(double degrees) =>
            new[] { (float)Math.Cos(degrees * Math.PI / 180d), (float)Math.Sin(degrees * Math.PI / 180d) };

        // Ids in ring order that do not follow the ring: reconstruction inserts
        // in primary-key order, and these tests are not about insertion order.
        private static int[] ScatteredIds(int first, int count) =>
            Enumerable.Range(0, count).Select(position => first + position * 37 % count).ToArray();

        private static void WithSingleLevel(Action action)
        {
            VectorIndexService.LevelRandomFactory = () => new SingleLevelRandom();
            try
            {
                action();
            }
            finally
            {
                VectorIndexService.LevelRandomFactory = null;
            }
        }

        // Each id linked to the next two in ring order; closed joins the ends.
        private static Dictionary<int, List<int>> RingLinks(int[] ids, bool closed)
        {
            var links = ids.ToDictionary(id => id, id => new List<int>());
            for (var i = 0; i < ids.Length; i++)
            {
                for (var step = 1; step <= 2; step++)
                {
                    if (!closed && i + step >= ids.Length) continue;
                    var other = ids[(i + step) % ids.Length];
                    links[ids[i]].Add(other);
                    links[other].Add(ids[i]);
                }
            }
            return links;
        }

        // Build the index normally, then install exact reciprocal level-zero
        // links: the regression must not depend on construction heuristics.
        private static ILiteCollection<VectorDocument> BuildRing(LiteDatabase db, Dictionary<int, double> angles,
            Dictionary<int, List<int>> links, int root)
        {
            var docs = db.GetCollection<VectorDocument>("docs");
            VectorIndexService.LevelRandomFactory = () => new SingleLevelRandom();
            try
            {
                docs.Insert(angles.Select(pair => new VectorDocument { Id = pair.Key, Embedding = RingVector(pair.Value) }));
                docs.EnsureIndex("embedding_idx", "$.Embedding", new VectorIndexOptions(2, VectorDistanceMetric.Cosine));
                db.BeginTrans().Should().BeTrue();
                // Acquire the collection's write snapshot before rewriting links.
                docs.Update(new VectorDocument { Id = root, Embedding = RingVector(angles[root]) }).Should().BeTrue();
            }
            finally
            {
                VectorIndexService.LevelRandomFactory = null;
            }
            InspectVectorIndex(db, "docs", (snapshot, collation, metadata) =>
            {
                var lookup = new DatafileLookup(new DataService(snapshot, snapshot.MaxItemsCount), false, null);
                var nodes = new Dictionary<int, PageAddress>();
                var visited = new HashSet<PageAddress>();
                var pending = new Stack<PageAddress>();
                pending.Push(metadata.Root);
                while (pending.Count > 0)
                {
                    var address = pending.Pop();
                    if (!visited.Add(address)) continue;
                    var node = snapshot.GetPage<VectorIndexPage>(address.PageID).GetNode(address.Index);
                    node.LevelCount.Should().Be(1);
                    nodes.Add(lookup.Load(node.DataBlock)["_id"].AsInt32, address);
                    foreach (var neighbor in node.GetNeighbors(0)) pending.Push(neighbor);
                }
                nodes.Keys.Should().BeEquivalentTo(links.Keys);
                foreach (var pair in links)
                    snapshot.GetPage<VectorIndexPage>(nodes[pair.Key].PageID).GetNode(nodes[pair.Key].Index)
                        .SetNeighbors(0, pair.Value.Select(id => nodes[id]).ToArray());
                metadata.Root = nodes[root];
                snapshot.CollectionPage.IsDirty = true;
                return true;
            }).Should().BeTrue();
            db.Commit().Should().BeTrue();
            return docs;
        }

        // Ids a bounded Top-1 query does not return for their own vector.
        private static int[] HiddenVectors(ILiteCollection<VectorDocument> docs) => docs.FindAll().ToArray()
            .Where(document => docs.Query().TopKNear(x => x.Embedding, document.Embedding, 1).ToArray()
                .Select(x => x.Id).SingleOrDefault() != document.Id)
            .Select(document => document.Id).OrderBy(id => id).ToArray();

        private static int[] NeighborIds(LiteDatabase db, int id) => InspectVectorIndex(db, "docs", (snapshot, collation, metadata) =>
        {
            var lookup = new DatafileLookup(new DataService(snapshot, snapshot.MaxItemsCount), false, null);
            int Id(VectorIndexNode node) => lookup.Load(node.DataBlock)["_id"].AsInt32;
            VectorIndexNode Node(PageAddress address) => snapshot.GetPage<VectorIndexPage>(address.PageID).GetNode(address.Index);
            var visited = new HashSet<PageAddress>();
            var pending = new Stack<PageAddress>();
            pending.Push(metadata.Root);
            while (pending.Count > 0)
            {
                var address = pending.Pop();
                if (!visited.Add(address)) continue;
                if (Id(Node(address)) == id) return Node(address).GetNeighbors(0).Select(x => Id(Node(x))).ToArray();
                foreach (var neighbor in Node(address).GetNeighbors(0)) pending.Push(neighbor);
            }
            return Array.Empty<int>();
        });

        private static void AssertRepairDeferred(LiteDatabase db, bool expected) =>
            InspectVectorIndex(db, "docs", (snapshot, collation, metadata) =>
                snapshot.CollectionPage.GetVectorIndexes().Single().Index.VectorRepairDeferred).Should().Be(expected);

        private sealed class SingleLevelRandom : Random
        {
            public override double NextDouble() => 0.75;
        }
    }
}
