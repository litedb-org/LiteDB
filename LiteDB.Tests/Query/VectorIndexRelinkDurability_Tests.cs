#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.Reflection;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    public partial class VectorIndex_Tests
    {
        // Vectors a delete could not re-link are counted and reported only once its
        // commit is durable. With group commit the durable log flush is the ticket wait
        // after the WAL index confirmation, so a failed flush must publish nothing.
        // Injected sync errors and trace listeners are process-wide: run alone.
        [Collection(NativeFileSyncCollection.Name)]
        public class RelinkDurability
        {
            [Fact]
            public void Failed_durable_flush_neither_counts_nor_reports_relink_failures()
            {
                using var file = new TempFile();
                using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.CheckpointSize = 0;
                var docs = BuildStrandedNeighbour(db, false, 180.5, out _);
                using var listener = new HiddenVectorListener();
                Trace.Listeners.Add(listener);
                try
                {
                    var syncs = 0;
                    Exception failure = null;
                    NativeFileSync.SimulateErrno = path =>
                    {
                        if (!path.EndsWith("-log.db", StringComparison.Ordinal)) return 0;
                        syncs++;
                        return 5; // EIO
                    };
                    try { docs.Delete(100); }
                    catch (Exception error) { failure = error; }
                    finally { NativeFileSync.SimulateErrno = null; }

                    failure.Should().NotBeNull("the commit's durable log flush failed");
                    syncs.Should().BeGreaterThan(0, "the delete's commit reached the log flush");
                    // Publish is synchronous: a zero count also means no warning was queued.
                    Header(engine).VectorRelinkFailures.Get("docs", "embedding_idx").Should().Be(0,
                        "a commit whose flush failed is not durable and counts nothing");
                    listener.Drain().Should().BeEmpty("a commit whose flush failed reports no hidden vectors");
                }
                finally { Trace.Listeners.Remove(listener); }
            }

            // The same delete with a working flush: the case above is not vacuous.
            [Fact]
            public void Successful_durable_flush_counts_and_reports_relink_failures()
            {
                using var file = new TempFile();
                using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.CheckpointSize = 0;
                var docs = BuildStrandedNeighbour(db, false, 180.5, out _);
                using var listener = new HiddenVectorListener();
                Trace.Listeners.Add(listener);
                try
                {
                    docs.Delete(100).Should().BeTrue();
                    listener.Reported.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    listener.Drain().Should().ContainSingle().Which.Should().Contain("could not re-link 1 vector(s)");
                    RelinkFailures(db).Should().Be(1);
                }
                finally { Trace.Listeners.Remove(listener); }
            }

            private static HeaderPage Header(LiteEngine engine) => (HeaderPage)typeof(LiteEngine)
                .GetField("_header", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
        }
    }
}
#endif
