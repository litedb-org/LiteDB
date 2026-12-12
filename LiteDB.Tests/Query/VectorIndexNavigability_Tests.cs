using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    // Vectors on a circle form a ring. A reciprocal, connected level-zero graph
    // can still hide vectors there: once the only short link across an arc is
    // gone, the rest of the ring is a detour the best-first search abandons as
    // soon as its 32 results are all closer to the target.
    public partial class VectorIndex_Tests
    {
        [Theory]
        [InlineData(false, VectorDistanceMetric.Cosine, 2, false)]
        [InlineData(true, VectorDistanceMetric.Cosine, 2, false)]
        [InlineData(false, VectorDistanceMetric.Euclidean, 2, false)]
        // External vectors: every search of the repair reads them through the data service.
        [InlineData(false, VectorDistanceMetric.Cosine, 2048, false)]
        // The repair's own queries descend from a two-level root like any other query.
        [InlineData(false, VectorDistanceMetric.Cosine, 2, true)]
        public void Removing_the_only_short_link_keeps_former_neighbours_searchable(
            bool update, VectorDistanceMetric metric, int dimensions, bool upperLevel)
        {
            using var db = new LiteDatabase(":memory:");
            var docs = BuildBridgedRing(db, metric, dimensions, upperLevel ? new[] { 19, 10 } : null);
            HiddenVectors(docs).Should().BeEmpty("the installed ring is searchable while id 1 bridges it");

            // A single-level replacement keeps the entry point where it is.
            if (update) WithSingleLevel(() => docs.Update(new VectorDocument { Id = 1, Embedding = RingVector(182.5, dimensions) }).Should().BeTrue());
            else docs.Delete(1).Should().BeTrue();

            AssertRepairDeferred(db, false);
            AssertConnectivity(db, update ? 72 : 71);
            // Before the fix the survivors stayed connected the long way round and
            // ids 69..72 were never returned again, not even for their own value.
            HiddenVectors(docs).Should().BeEmpty();
            var target = RingVector(357, dimensions);
            docs.Query().TopKNear(x => x.Embedding, target, 4).ToArray().Select(x => x.Id).Should()
                .Equal(ComputeExpectedRanking(docs.FindAll(), target, metric, 4).Select(x => x.Id));
        }

        [Fact]
        public void A_rolled_back_repair_restores_the_graph_and_repeats()
        {
            using var db = new LiteDatabase(":memory:");
            var docs = BuildBridgedRing(db, VectorDistanceMetric.Cosine, 2, null);
            var installed = GraphFingerprint(db);

            db.BeginTrans().Should().BeTrue();
            docs.Delete(1).Should().BeTrue();
            HiddenVectors(docs).Should().BeEmpty("the writer's own queries see the re-linked neighbour");
            GraphFingerprint(db).Should().NotBe(installed);
            db.Rollback().Should().BeTrue();

            GraphFingerprint(db).Should().Be(installed, "the delete and its re-link share one transaction");
            docs.FindById(1).Should().NotBeNull();
            HiddenVectors(docs).Should().BeEmpty();
            docs.Delete(1).Should().BeTrue();
            AssertConnectivity(db, 71);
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
                // What deletion could leave behind before this repair: 71 vectors at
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

        // Seventy-two vectors five degrees apart, each linked two steps either
        // way. Only id 1 (0 degrees) connects ids 72 and 2 across its position.
        private static ILiteCollection<VectorDocument> BuildBridgedRing(LiteDatabase db, VectorDistanceMetric metric,
            int dimensions, int[] upper)
        {
            var links = RingLinks(Enumerable.Range(1, 72).ToArray(), closed: true);
            links[72].Remove(2);
            links[2].Remove(72);
            return BuildGraph(db, Enumerable.Range(1, 72).ToDictionary(id => id, id => RingVector(5d * (id - 1), dimensions)),
                links, root: 19, metric, upper);
        }

        private static float[] RingVector(double degrees, int dimensions = 2)
        {
            var vector = new float[dimensions];
            vector[0] = (float)Math.Cos(degrees * Math.PI / 180d);
            vector[1] = (float)Math.Sin(degrees * Math.PI / 180d);
            return vector;
        }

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

        private static ILiteCollection<VectorDocument> BuildRing(LiteDatabase db, Dictionary<int, double> angles,
            Dictionary<int, List<int>> links, int root) => BuildGraph(db,
                angles.ToDictionary(pair => pair.Key, pair => RingVector(pair.Value)), links, root, VectorDistanceMetric.Cosine);

        // Build the index normally, then install exact reciprocal level-zero
        // links: the regression must not depend on construction heuristics.
        // upper is an optional chain of ids that also get a level-one list.
        private static ILiteCollection<VectorDocument> BuildGraph(LiteDatabase db, Dictionary<int, float[]> vectors,
            Dictionary<int, List<int>> links, int root, VectorDistanceMetric metric, int[] upper = null)
        {
            var docs = db.GetCollection<VectorDocument>("docs");
            WithSingleLevel(() =>
            {
                docs.Insert(vectors.Select(pair => new VectorDocument { Id = pair.Key, Embedding = pair.Value }));
                docs.EnsureIndex("embedding_idx", "$.Embedding",
                    new VectorIndexOptions((ushort)vectors.First().Value.Length, metric));
                db.BeginTrans().Should().BeTrue();
                // Acquire the collection's write snapshot before rewriting links.
                docs.Update(new VectorDocument { Id = root, Embedding = vectors[root] }).Should().BeTrue();
            });
            InspectVectorIndex(db, "docs", (snapshot, collation, metadata) =>
            {
                VectorIndexNode Node(PageAddress address) => snapshot.GetPage<VectorIndexPage>(address.PageID).GetNode(address.Index);
                var nodes = NodesById(snapshot, metadata);
                nodes.Keys.Should().BeEquivalentTo(links.Keys);
                foreach (var pair in links)
                {
                    Node(nodes[pair.Key]).LevelCount.Should().Be(1);
                    Node(nodes[pair.Key]).SetNeighbors(0, pair.Value.Select(id => nodes[id]).ToArray());
                }
                for (var i = 0; upper != null && i < upper.Length; i++)
                {
                    Node(nodes[upper[i]]).SetLevelCount(2);
                    Node(nodes[upper[i]]).SetNeighbors(1, new[] { i - 1, i + 1 }.Where(other => other >= 0 && other < upper.Length)
                        .Select(other => nodes[upper[other]]).ToArray());
                }
                metadata.Root = nodes[root];
                snapshot.CollectionPage.IsDirty = true;
                return true;
            }).Should().BeTrue();
            db.Commit().Should().BeTrue();
            return docs;
        }

        // Every node reachable from the root at level zero, by document id.
        private static Dictionary<int, PageAddress> NodesById(Snapshot snapshot, VectorIndexMetadata metadata)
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
                nodes.Add(lookup.Load(node.DataBlock)["_id"].AsInt32, address);
                foreach (var neighbor in node.GetNeighbors(0)) pending.Push(neighbor);
            }
            return nodes;
        }

        // Level-zero neighbours of one document, as document ids.
        private static int[] NeighborIds(LiteDatabase db, int id) => InspectVectorIndex(db, "docs", (snapshot, collation, metadata) =>
        {
            var nodes = NodesById(snapshot, metadata);
            var ids = nodes.ToDictionary(pair => pair.Value, pair => pair.Key);
            return snapshot.GetPage<VectorIndexPage>(nodes[id].PageID).GetNode(nodes[id].Index).GetNeighbors(0)
                .Select(address => ids[address]).OrderBy(x => x).ToArray();
        });

        private static string GraphFingerprint(LiteDatabase db) => InspectVectorIndex(db, "docs", (snapshot, collation, metadata) =>
        {
            var nodes = NodesById(snapshot, metadata);
            var ids = nodes.ToDictionary(pair => pair.Value, pair => pair.Key);
            return ids[metadata.Root] + ";" + string.Join(";", nodes.OrderBy(pair => pair.Key).Select(pair =>
            {
                var node = snapshot.GetPage<VectorIndexPage>(pair.Value.PageID).GetNode(pair.Value.Index);
                return pair.Key + ":" + string.Join("|", Enumerable.Range(0, node.LevelCount).Select(level =>
                    string.Join(",", node.GetNeighbors(level).Select(address => ids[address]))));
            }));
        });

        // Ids a bounded Top-1 query does not return for their own vector.
        private static int[] HiddenVectors(ILiteCollection<VectorDocument> docs) => docs.FindAll().ToArray()
            .Where(document => docs.Query().TopKNear(x => x.Embedding, document.Embedding, 1).ToArray()
                .Select(x => x.Id).SingleOrDefault() != document.Id)
            .Select(document => document.Id).OrderBy(id => id).ToArray();

        private static void AssertRepairDeferred(LiteDatabase db, bool expected) =>
            InspectVectorIndex(db, "docs", (snapshot, collation, metadata) =>
                snapshot.CollectionPage.GetVectorIndexes().Single().Index.VectorRepairDeferred).Should().Be(expected);

        private sealed class SingleLevelRandom : Random
        {
            public override double NextDouble() => 0.75;
        }
    }
}
