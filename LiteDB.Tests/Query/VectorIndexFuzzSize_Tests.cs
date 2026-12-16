using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    // Search quality at the sizes the vector fuzz target works at (at most 99
    // vectors, ids 1..99), with seeded data and levels (issue #3156). A vector
    // is found when a Top-8 query for its own value returns it, or eight
    // results at least as close (equal vectors, larger dot products): the
    // fuzz target's VectorNeighborOracle definition.
    public partial class VectorIndex_Tests
    {
        public static IEnumerable<object[]> FuzzSizedPairs() =>
            from dims in new[] { 2, 3, 8, 32, 256, 2048 }
            from metric in new[] { VectorDistanceMetric.Euclidean, VectorDistanceMetric.Cosine, VectorDistanceMetric.DotProduct }
            select new object[] { dims, metric };

        [Theory]
        [MemberData(nameof(FuzzSizedPairs))]
        public void Fuzz_sized_inserts_hide_no_vector_and_keep_recall(int dims, VectorDistanceMetric metric)
        {
            try
            {
                var scenario = new FuzzSizedScenario(dims, metric, 1);
                scenario.Hidden().Should().BeEmpty("every stored vector is returned for its own value");

                // Functional recall, not timing: mean recall@10 of 30 random targets against the exact ranking.
                var recall = Enumerable.Range(0, 30).Average(_ => scenario.Recall(10));
                recall.Should().BeGreaterThanOrEqualTo(0.9);
            }
            finally { VectorIndexService.LevelRandomFactory = null; }
        }

        // Scenarios in which dev at 9bd4c583a, which checked only "exposed"
        // neighbours and checked an update before its insert, hid a neighbour a
        // query found before the mutation without counting it. Every delete and
        // update is checked; afterwards no stored vector may be hidden at all.
        [Theory]
        [InlineData(2, VectorDistanceMetric.Cosine, 1, 400)]
        [InlineData(2, VectorDistanceMetric.Cosine, 2, 400)]
        [InlineData(32, VectorDistanceMetric.Euclidean, 1, 400)]
        [InlineData(256, VectorDistanceMetric.Euclidean, 1, 400)]
        [InlineData(256, VectorDistanceMetric.Euclidean, 2, 400)]
        public void Fuzz_sized_churn_never_hides_a_neighbour_a_query_found_before(int dims, VectorDistanceMetric metric,
            int seed, int operations)
        {
            try
            {
                var scenario = new FuzzSizedScenario(dims, metric, seed);
                // The recall queries of the insert test come first in these seeded scenarios.
                for (var query = 0; query < 30; query++) scenario.Recall(10);
                var violations = new List<string>();
                for (var step = 1; step <= operations; step++)
                {
                    var violation = scenario.Mutate();
                    if (violation != null) violations.Add($"step {step}: {violation}");
                }
                violations.Should().BeEmpty();
                scenario.RelinkFailures().Should().Be(0);
                scenario.Hidden().Should().BeEmpty();
                AssertRepairDeferred(scenario.Db, false);
            }
            finally { VectorIndexService.LevelRandomFactory = null; }
        }

        private sealed class FuzzSizedScenario
        {
            private readonly int _dims;
            private readonly VectorDistanceMetric _metric;
            private readonly Random _random;
            private readonly ILiteCollection<VectorDocument> _docs;
            private readonly Dictionary<int, VectorDocument> _model = new Dictionary<int, VectorDocument>();

            internal FuzzSizedScenario(int dims, VectorDistanceMetric metric, int seed)
            {
                _dims = dims;
                _metric = metric;
                SeedLevels(seed * 7919 + dims);
                _random = new Random(seed * 31 + dims + (int)metric * 1000);
                this.Db = new LiteDatabase(":memory:");
                _docs = this.Db.GetCollection<VectorDocument>("docs");
                _docs.EnsureIndex("embedding_idx", "$.Embedding", new VectorIndexOptions((ushort)dims, metric));
                for (var id = 1; id <= 99; id++)
                {
                    var document = new VectorDocument { Id = id, Embedding = this.NextVector() };
                    _docs.Insert(document);
                    _model[id] = document;
                }
            }

            internal LiteDatabase Db { get; }

            internal int[] Hidden() => _model.Keys.Where(id => !this.Finds(id)).OrderBy(id => id).ToArray();

            internal int RelinkFailures() => this.Db.Execute(
                "SELECT $ FROM $indexes WHERE collection = 'docs' AND name = 'embedding_idx'").ToEnumerable()
                .Single().AsDocument["vectorRelinkFailures"].AsInt32;

            internal double Recall(int k)
            {
                var target = this.NextVector();
                var exact = new HashSet<int>(ComputeExpectedRanking(_model.Values, target, _metric, k).Select(x => x.Id));
                return _docs.Query().TopKNear(x => x.Embedding, target, k).ToArray().Count(x => exact.Contains(x.Id)) / (double)k;
            }

            // One upsert (three in four) or delete of a random id, as the fuzz
            // target draws them. Returns the violation, or null.
            internal string Mutate()
            {
                var id = _random.Next(1, 100);
                var update = _random.Next(4) < 3;
                var found = _model.ContainsKey(id) ? this.Neighbors(id).Where(this.Finds).ToArray() : new int[0];
                var reported = this.RelinkFailures();
                if (update)
                {
                    var document = new VectorDocument { Id = id, Embedding = this.NextVector() };
                    _docs.Upsert(document);
                    _model[id] = document;
                }
                else
                {
                    _docs.Delete(id);
                    _model.Remove(id);
                }
                var hidden = found.Where(other => _model.ContainsKey(other) && !this.Finds(other)).ToArray();
                return hidden.Length > this.RelinkFailures() - reported
                    ? $"{(update ? "update" : "delete")} of {id} hid {string.Join(",", hidden)}"
                    : null;
            }

            private bool Finds(int id)
            {
                var own = _model[id].Embedding;
                var returned = VectorIndexService.DefaultEfSearch / 4;
                var results = _docs.Query().TopKNear(x => x.Embedding, own, Math.Min(_model.Count, returned)).ToArray();
                if (results.Any(x => x.Id == id)) return true;
                var self = ComputeReferenceMetrics(own, own, _metric);
                return results.Length == returned && results.All(x =>
                {
                    var score = ComputeReferenceMetrics(x.Embedding, own, _metric);
                    return _metric == VectorDistanceMetric.DotProduct
                        ? score.Similarity >= self.Similarity - 1e-6 * Math.Max(1d, Math.Abs(self.Similarity))
                        : score.Distance <= self.Distance + 1e-6;
                });
            }

            private int[] Neighbors(int id) => InspectVectorIndex(this.Db, "docs", (snapshot, collation, metadata) =>
            {
                var nodes = NodesById(snapshot, metadata);
                var ids = nodes.ToDictionary(pair => pair.Value, pair => pair.Key);
                return snapshot.GetPage<VectorIndexPage>(nodes[id].PageID).GetNode(nodes[id].Index).GetNeighbors(0)
                    .Select(x => ids[x]).ToArray();
            });

            private float[] NextVector()
            {
                var vector = Enumerable.Range(0, _dims).Select(_ => (float)(_random.NextDouble() * 2d - 1d)).ToArray();
                if (vector.All(value => Math.Abs(value) < 1e-8f)) vector[0] = 1f;
                return vector;
            }
        }
    }
}
