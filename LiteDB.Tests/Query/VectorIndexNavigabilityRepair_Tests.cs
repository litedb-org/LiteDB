using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    // The decisions inside the repair of a deleted node's neighbourhood: which
    // former neighbours it queries, when it re-links, and what it does when no
    // candidate can take the link. All graphs are installed, single level.
    public partial class VectorIndex_Tests
    {
        [Theory]
        [InlineData(true, 180.5)]
        [InlineData(false, 180.5)]
        // Here a query finds id 105 before the delete, so it is re-linked too, and
        // its bridge to id 103 then makes id 103 reachable again: nothing to report.
        [InlineData(false, 0.5)]
        public void A_hidden_neighbour_is_relinked_or_reported_without_deferring_the_index(bool replaceable, double pendant)
        {
            using var db = new LiteDatabase(":memory:");
            // A ring of 69 vectors at 10..350 degrees. Id 100 (0 degrees) is the
            // only link between id 101 (4 degrees) and id 103 (356 degrees), each
            // with seven neighbours on its own side, and the only link of id 105.
            // Half a ring away, no query reaches id 105 to begin with.
            var ring = ScatteredIds(2, 69);
            var angles = Enumerable.Range(0, 69).ToDictionary(position => ring[position], position => 5d * (position + 2));
            var links = RingLinks(ring, closed: false);
            foreach (var extra in new Dictionary<int, double> { [100] = 0, [101] = 4, [103] = 356, [105] = pendant })
            {
                angles.Add(extra.Key, extra.Value);
                links.Add(extra.Key, new List<int>());
            }
            void Link(int left, int right)
            {
                links[left].Add(right);
                links[right].Add(left);
            }
            foreach (var near in new[] { 103, 101, 105 }) Link(100, near);
            for (var i = 0; i < 7; i++)
            {
                Link(101, ring[i]);
                // Adjacent ring neighbours can replace one another; every third cannot.
                Link(103, ring[68 - (replaceable ? i : 3 * i)]);
            }
            var docs = BuildRing(db, angles, links, root: ring[16]);
            var hidden = pendant > 90 ? new[] { 105 } : new int[0];
            HiddenVectors(docs).Should().Equal(hidden);

            using var listener = new HiddenVectorListener();
            Trace.Listeners.Add(listener);
            try
            {
                // Connectivity repair bridges the stranded id 105 into the spare slot of
                // id 103, whose list is then full. No query reaches 103 any more.
                docs.Delete(100).Should().BeTrue();
                if (replaceable || pendant < 90)
                {
                    // Like a new insert: one replaceable link of 103 makes room for a
                    // link to the closest vector its own query reaches.
                    HiddenVectors(docs).Should().Equal(hidden);
                    listener.Drain().Should().Be(0);
                }
                else
                {
                    // No candidate can take a link to 103, so it and the end of the ring
                    // behind it have lower recall. That is reported; it is not a reason
                    // to stop using the graph.
                    listener.Reported.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    listener.Drain().Should().Be(1);
                    HiddenVectors(docs).Should().Contain(103).And.OnlyContain(id => id == 105 || angles[id] > 300);
                    docs.Query().WhereNear(x => x.Embedding, RingVector(356), double.MaxValue).ToArray().Select(x => x.Id)
                        .Should().BeEquivalentTo(angles.Keys.Where(id => id != 100));
                }
            }
            finally { Trace.Listeners.Remove(listener); }

            // The structural invariants hold either way, and queries keep using the graph.
            docs.Count().Should().Be(72);
            AssertRepairDeferred(db, false);
            AssertConnectivity(db, 72);
            docs.Query().TopKNear(x => x.Embedding, RingVector(356), 1).GetPlan()["index"]["mode"].AsString.Should()
                .Be("VECTOR INDEX SEARCH");
            docs.Query().TopKNear(x => x.Embedding, RingVector(90), 3).ToArray().Select(x => x.Id).Should()
                .Equal(ComputeExpectedRanking(docs.FindAll(), RingVector(90), VectorDistanceMetric.Cosine, 3).Select(x => x.Id));
        }

        [Fact]
        public void A_relink_the_query_does_not_reach_tries_the_next_candidate()
        {
            using var db = new LiteDatabase(":memory:");
            // Euclidean plane. Id 1 sits at the origin behind id 2; 36 vectors spiral
            // around it at radius 1.2..1.9 (ids 100..135). Id 3 at (1, 0) is the
            // closest vector the query for the origin reaches, but only through id
            // 100, and its list is full: id 100, id 4 and six far vectors.
            var vectors = new Dictionary<int, float[]>
            {
                [1] = new[] { 0f, 0f }, [2] = new[] { 0.3f, 0f }, [3] = new[] { 1f, 0f }, [4] = new[] { 1f, 1.9f },
                [5] = new[] { 2.5f, 1f }, [6] = new[] { 2.6f, 0.5f }, [7] = new[] { 2.7f, 0f },
                [8] = new[] { 2.6f, -0.5f }, [9] = new[] { 2.5f, -1f }, [10] = new[] { 2.2f, -1.5f }
            };
            var spiral = Enumerable.Range(100, 36).ToArray();
            foreach (var id in spiral)
            {
                var radians = (180d + 10d * (id - 100)) * Math.PI / 180d;
                var radius = 1.2d + 0.02d * (id - 100);
                vectors.Add(id, new[] { (float)(radius * Math.Cos(radians)), (float)(radius * Math.Sin(radians)) });
            }
            var links = RingLinks(spiral, closed: false);
            foreach (var id in Enumerable.Range(1, 10)) links.Add(id, new List<int>());
            void Link(int left, int right)
            {
                links[left].Add(right);
                links[right].Add(left);
            }
            Link(2, 1);
            Link(2, 101);
            Link(1, 5);
            Link(3, 100);
            Link(3, 4);
            Link(4, 100);
            foreach (var far in Enumerable.Range(5, 6)) Link(3, far);
            var docs = BuildGraph(db, vectors, links, root: 118, VectorDistanceMetric.Euclidean);
            int Nearest() => docs.Query().TopKNear(x => x.Embedding, vectors[1], 1).ToArray().Single().Id;
            Nearest().Should().Be(1);

            docs.Delete(2).Should().BeTrue();

            // The first link (to id 3) costs id 3 its link to id 100, the only way the
            // query reached it; the origin stays hidden until id 100 takes a link too.
            Nearest().Should().Be(1);
            NeighborIds(db, 1).Should().Equal(3, 5, 100);
            NeighborIds(db, 3).Should().NotContain(100);
            AssertConnectivity(db, 45);
        }

        private sealed class HiddenVectorListener : TraceListener
        {
            private int _reports;
            internal ManualResetEventSlim Reported { get; } = new ManualResetEventSlim();
            public override void Write(string message) { }
            public override void WriteLine(string message) { }
            public override void TraceEvent(TraceEventCache cache, string source, TraceEventType type, int id, string message)
            {
                if (type != TraceEventType.Warning || !message.Contains("'docs.embedding_idx' could not re-link")) return;
                Interlocked.Increment(ref _reports);
                Reported.Set();
            }

            // Reports are queued to the thread pool; let anything already queued run.
            internal int Drain()
            {
                using var drained = new ManualResetEventSlim();
                ThreadPool.QueueUserWorkItem(_ => drained.Set());
                drained.Wait(TimeSpan.FromSeconds(10));
                Thread.Sleep(100);
                return Volatile.Read(ref _reports);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) Reported.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
