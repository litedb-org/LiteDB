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
            var docs = BuildStrandedNeighbour(db, replaceable, pendant, out var angles);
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
                    listener.Drain().Should().BeEmpty();
                }
                else
                {
                    // No candidate can take a link to 103, so it and the end of the ring
                    // behind it have lower recall. That is reported; it is not a reason
                    // to stop using the graph.
                    listener.Reported.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    listener.Drain().Should().ContainSingle().Which.Should().Contain("could not re-link 1 vector(s)");
                    HiddenVectors(docs).Should().Contain(103).And.OnlyContain(id => id == 105 || angles[id] > 300);
                    docs.Query().WhereNear(x => x.Embedding, RingVector(356), double.MaxValue).ToArray().Select(x => x.Id)
                        .Should().BeEquivalentTo(angles.Keys.Where(id => id != 100));
                }
            }
            finally { Trace.Listeners.Remove(listener); }

            // `$indexes` counts the vector in memory; nothing is persisted for it.
            RelinkFailures(db).Should().Be(replaceable || pendant < 90 ? 0 : 1);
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
        public void A_vector_no_delete_could_relink_counts_and_reports_only_when_its_transaction_commits()
        {
            using var db = new LiteDatabase(":memory:");
            var docs = BuildStrandedNeighbour(db, replaceable: false, pendant: 180.5, out _);
            using var listener = new HiddenVectorListener();
            Trace.Listeners.Add(listener);
            try
            {
                db.BeginTrans().Should().BeTrue();
                docs.Delete(100).Should().BeTrue();
                RelinkFailures(db).Should().Be(0, "an open transaction has published nothing");
                db.Rollback().Should().BeTrue();
                // The delete never happened: no count, no warning.
                listener.Drain().Should().BeEmpty();
                RelinkFailures(db).Should().Be(0);
                docs.FindById(100).Should().NotBeNull();

                // One bulk delete, one transaction: the stranding delete, then two more.
                docs.DeleteMany(x => x.Id == 100 || x.Id == 101 || x.Id == 105).Should().Be(3);
                listener.Reported.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                listener.Drain().Should().ContainSingle().Which.Should().Contain("could not re-link 1 vector(s)");
                RelinkFailures(db).Should().Be(1);
            }
            finally { Trace.Listeners.Remove(listener); }
        }

        [Fact]
        public void Several_vectors_of_one_transaction_are_one_report_per_index()
        {
            using var db = new LiteDatabase(":memory:");
            BuildBridgedRing(db, VectorDistanceMetric.Cosine, 2, null);
            using var listener = new HiddenVectorListener();
            Trace.Listeners.Add(listener);
            try
            {
                // Two deletes of one transaction each recorded a vector they could not re-link.
                InspectVectorIndex(db, "docs", (snapshot, collation, metadata) =>
                {
                    snapshot.AddVectorRelinkFailures("embedding_idx", 1);
                    snapshot.AddVectorRelinkFailures("embedding_idx", 1);
                    return true;
                }).Should().BeTrue();
                listener.Reported.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                listener.Drain().Should().ContainSingle().Which.Should().Contain("could not re-link 2 vector(s)");
                RelinkFailures(db).Should().Be(2);
            }
            finally { Trace.Listeners.Remove(listener); }
        }

        // A ring of 69 vectors at 10..350 degrees. Id 100 (0 degrees) is the only
        // link between id 101 (4 degrees) and id 103 (356 degrees), each with seven
        // neighbours on its own side, and the only link of id 105. At 180.5 degrees
        // no query reaches id 105 to begin with. The neighbours of id 103 are
        // adjacent on the ring (they can replace one another) or every third.
        private static ILiteCollection<VectorDocument> BuildStrandedNeighbour(LiteDatabase db, bool replaceable,
            double pendant, out Dictionary<int, double> angles)
        {
            var ring = ScatteredIds(2, 69);
            angles = Enumerable.Range(0, 69).ToDictionary(position => ring[position], position => 5d * (position + 2));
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
                Link(103, ring[68 - (replaceable ? i : 3 * i)]);
            }
            return BuildRing(db, angles, links, root: ring[16]);
        }

        private static int RelinkFailures(LiteDatabase db) => db.Execute(
            "SELECT vectorRelinkFailures FROM $indexes WHERE collection = 'docs' AND name = 'embedding_idx'")
            .Single()["vectorRelinkFailures"].AsInt32;

        [Fact]
        public void Equal_vectors_that_displace_a_neighbour_do_not_trigger_a_relink()
        {
            using var db = new LiteDatabase(":memory:");
            // Ring ids 2..70 at 10..350 degrees. Id 1 and ids 201..209 are the same
            // vector (0 degrees). Id 1 is reached only through id 100 (2 degrees);
            // its other link goes to id 36, half a ring away. The nine copies hang
            // off id 2 in a chain.
            var ring = Enumerable.Range(2, 69).ToArray();
            var angles = ring.ToDictionary(id => id, id => 5d * id);
            var links = RingLinks(ring, closed: false);
            foreach (var id in new[] { 1, 100 }.Concat(Enumerable.Range(201, 9)))
            {
                angles.Add(id, id == 100 ? 2 : 0);
                links.Add(id, new List<int>());
            }
            void Link(int left, int right)
            {
                links[left].Add(right);
                links[right].Add(left);
            }
            Link(100, 1);
            Link(100, 2);
            Link(1, 36);
            Link(2, 201);
            for (var id = 201; id < 209; id++) Link(id, id + 1);
            var docs = BuildRing(db, angles, links, root: 18);

            docs.Delete(100).Should().BeTrue();

            // Its own query no longer visits id 1, but returns eight vectors that are
            // equally close. That is a tie a bounded query may break either way, not
            // a hidden vector, and nothing is re-linked.
            NeighborIds(db, 1).Should().Equal(36);
            AssertConnectivity(db, 79);
            docs.Query().TopKNear(x => x.Embedding, RingVector(0), 8).ToArray()
                .Should().OnlyContain(x => x.Embedding[0] == 1f && x.Embedding[1] == 0f);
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
            // query reached it, and the origin stays hidden. That attempt is undone,
            // so id 3 keeps its list, and id 100 takes the link instead.
            Nearest().Should().Be(1);
            NeighborIds(db, 1).Should().Equal(5, 100);
            NeighborIds(db, 3).Should().Equal(4, 5, 6, 7, 8, 9, 10, 100);
            AssertConnectivity(db, 45);
        }

        [Fact]
        public void Neighbours_already_hidden_before_a_delete_are_left_alone()
        {
            using var db = new LiteDatabase(":memory:");
            // The open ring of the legacy case: 71 vectors at 5..355 degrees with no
            // link across 0 degrees, so its far end is hidden. Id 100 (356 degrees)
            // links id 71 (355) and id 101 (358), which also hangs off id 68.
            var ids = Enumerable.Range(1, 71).ToArray();
            var angles = ids.ToDictionary(id => id, id => 5d * id);
            var links = RingLinks(ids, closed: false);
            angles.Add(100, 356);
            angles.Add(101, 358);
            links.Add(100, new List<int> { 71, 101 });
            links.Add(101, new List<int> { 100, 68 });
            links[71].Add(100);
            links[68].Add(101);
            var docs = BuildRing(db, angles, links, root: 18);
            var hidden = HiddenVectors(docs);
            hidden.Should().Contain(new[] { 71, 100, 101 });

            docs.Delete(100).Should().BeTrue();

            // The delete hid nothing that a query found before, so it changes nothing
            // else: an old graph is repaired by Rebuild, not piecemeal by later writes.
            HiddenVectors(docs).Should().Equal(hidden.Where(id => id != 100));
            NeighborIds(db, 71).Should().Equal(69, 70);
            NeighborIds(db, 101).Should().Equal(68);
            AssertConnectivity(db, 72);
        }

        [Fact]
        public void A_neighbour_that_only_the_other_one_cannot_step_towards_is_still_checked()
        {
            using var db = new LiteDatabase(":memory:");
            // The bridged ring, but id 1 links only ids 3 and 72, in that order. Id 3
            // can step towards id 72 through id 2; id 72 has no neighbour closer to id 3.
            var links = RingLinks(Enumerable.Range(1, 72).ToArray(), closed: true);
            foreach (var id in new[] { 2, 71, 72 }) links[id].Remove(1);
            links[72].Remove(2);
            links[2].Remove(72);
            links[1] = new List<int> { 3, 72 };
            links[72].Add(1);
            var docs = BuildGraph(db, Enumerable.Range(1, 72).ToDictionary(id => id, id => RingVector(5d * (id - 1))),
                links, root: 19, VectorDistanceMetric.Cosine);
            HiddenVectors(docs).Should().BeEmpty();

            docs.Delete(1).Should().BeTrue();

            HiddenVectors(docs).Should().BeEmpty();
            AssertConnectivity(db, 71);
        }

        private sealed class HiddenVectorListener : TraceListener
        {
            private readonly List<string> _reports = new List<string>();
            internal ManualResetEventSlim Reported { get; } = new ManualResetEventSlim();
            public override void Write(string message) { }
            public override void WriteLine(string message) { }
            public override void TraceEvent(TraceEventCache cache, string source, TraceEventType type, int id, string message)
            {
                if (type != TraceEventType.Warning || !message.Contains("'docs.embedding_idx' could not re-link")) return;
                lock (_reports) _reports.Add(message);
                Reported.Set();
            }

            // Reports are queued to the thread pool; let anything already queued run.
            internal string[] Drain()
            {
                using var drained = new ManualResetEventSlim();
                ThreadPool.QueueUserWorkItem(_ => drained.Set());
                drained.Wait(TimeSpan.FromSeconds(10));
                Thread.Sleep(100);
                lock (_reports) return _reports.ToArray();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) Reported.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
