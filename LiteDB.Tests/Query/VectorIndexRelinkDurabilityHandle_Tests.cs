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
        // RelinkDurability for a thread-independent transaction handle: its commit runs the
        // same ticket wait, so a failed durable flush must publish nothing either.
        [Collection(NativeFileSyncCollection.Name)]
        public class RelinkDurabilityHandle
        {
            [Fact]
            public void Failed_durable_flush_of_a_handle_commit_neither_counts_nor_reports_relink_failures()
            {
                using var file = new TempFile();
                using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.CheckpointSize = 0;
                BuildStrandedNeighbour(db, false, 180.5, out _);
                using var listener = new HiddenVectorListener();
                Trace.Listeners.Add(listener);
                try
                {
                    var tx = db.BeginTransaction();
                    tx.GetCollection<VectorDocument>("docs").Delete(100).Should().BeTrue();
                    var syncs = 0;
                    Exception failure = null;
                    NativeFileSync.SimulateErrno = path =>
                    {
                        if (!path.EndsWith("-log.db", StringComparison.Ordinal)) return 0;
                        syncs++;
                        return 5; // EIO
                    };
                    try { tx.Commit(); }
                    catch (Exception error) { failure = error; }
                    finally { NativeFileSync.SimulateErrno = null; }

                    failure.Should().NotBeNull("the handle commit's durable log flush failed");
                    syncs.Should().BeGreaterThan(0, "the handle commit reached the log flush");
                    tx.State.Should().NotBe(LiteTransactionState.Committed);
                    var header = (HeaderPage)typeof(LiteEngine)
                        .GetField("_header", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
                    header.VectorRelinkFailures.Get("docs", "embedding_idx").Should().Be(0,
                        "a handle commit whose flush failed is not durable and counts nothing");
                    listener.Drain().Should().BeEmpty("a handle commit whose flush failed reports no hidden vectors");
                    try { tx.Dispose(); } catch (LiteException) { }
                }
                finally { Trace.Listeners.Remove(listener); }
            }
        }
    }
}
#endif
