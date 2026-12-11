using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// The lease-file Shared path (the only one on .NET Framework and x86). Its pins hold no
    /// participant reference, so an ordinary Dispose already waited for their close. A Dispose from
    /// inside one of the connection's own calls leaves the live pin's close (engine, reader leases,
    /// native admission) to its holder thread; the outermost call returns only after it finished.
    /// </summary>
    public class SharedDisposeCompletion_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-dispose-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public SharedDisposeCompletion_Tests()
        {
            Directory.CreateDirectory(_directory);
            using var seed = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct });
            seed.GetCollection("docs").Insert(Enumerable.Range(1, 400).Select(Row));
        }

        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["payload"] = new string('x', 512) };

        private string DirectOpen()
        {
            try
            {
                using var direct = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct });
                direct.GetCollection("docs").Count().Should().Be(400);
                direct.GetCollection("admitted").FindAll().Select(doc => doc["_id"].AsInt32).Should().Equal(1000);
                return null;
            }
            catch (Exception error) { return error.GetType().Name + ": " + error.Message; }
        }

        // A lease-file pin that ended on its own (idle) runs its release on its holder thread; Dispose run there
        // (here from the release observer, outside any teardown frame) skips that holder instead of waiting for itself.
        [Fact]
        public void Lease_file_dispose_on_the_releasing_holder_thread_does_not_wait_for_itself()
        {
            var engine = new SharedEngine(new EngineSettings { Filename = Filename, SharedOneFile = false });
            TimeSpan? onHolder = null;
            Exception failure = null;
            LiteDB.Client.Shared.SharedOwnershipEvents.Releasing = _ =>
            {
                if (onHolder.HasValue || Thread.CurrentThread.Name != "LiteDB shared mutex holder") return;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                try { engine.Dispose(); }
                catch (Exception error) { failure = error; }
                onHolder = elapsed.Elapsed;
            };
            try
            {
                var pinned = false;
                using (var result = engine.Query("docs", new Query()))
                {
                    result.Read().Should().BeTrue();
                    IEnumerable<BsonDocument> Input()
                    {
                        pinned = engine.Pin != null;
                        yield return Row(1000);
                    }
                    engine.Insert("admitted", Input(), BsonAutoId.Int32).Should().Be(1);
                }
                pinned.Should().BeTrue("the write ran under the streamed result's pin");
                // The pin ends on its idle limit; its holder releases and the observer disposes there.
                SpinWait.SpinUntil(() => onHolder.HasValue, TimeSpan.FromSeconds(30)).Should().BeTrue();
            }
            finally { LiteDB.Client.Shared.SharedOwnershipEvents.Releasing = null; }
            failure.Should().BeNull();
            onHolder.Value.Should().BeLessThan(TimeSpan.FromTicks(SharedEngine.DisposeCallWait.Ticks / 2), "the holder does not wait for its own release");
            WindowsFileRelease.Retry(() => { using var direct = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct }); });
        }

        [Fact]
        public void Lease_file_dispose_inside_a_call_completes_when_the_outermost_call_returns()
        {
            var engine = new SharedEngine(new EngineSettings { Filename = Filename, SharedOneFile = false });
            using var reached = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            using var returned = new ManualResetEventSlim();
            engine.OwnershipStage = stage =>
            {
                if (stage != "before-tenure-close" || reached.IsSet) return;
                reached.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The pin's close was not resumed.");
            };
            string early = null;
            var pinned = false;
            try
            {
                var call = Task.Run(() =>
                {
                    // A streamed result keeps a pin on this thread; the insert runs inside it.
                    using var result = engine.Query("docs", new Query());
                    result.Read().Should().BeTrue();
                    IEnumerable<BsonDocument> Input()
                    {
                        pinned = engine.Pin != null;
                        engine.Dispose();
                        yield return Row(1000);
                    }
                    var inserted = engine.Insert("admitted", Input(), BsonAutoId.Int32);
                    // Phase 3 returned here while the holder still owned the engine, the leases and admission.
                    if (!resume.IsSet) early = this.DirectOpen() ?? "nothing failed";
                    returned.Set();
                    return inserted;
                });
                reached.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the forced pin starts its close on the holder");
                returned.Wait(TimeSpan.FromMilliseconds(500));
                resume.Set();
                call.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                call.Result.Should().Be(1);
            }
            finally { resume.Set(); }
            pinned.Should().BeTrue("Dispose ran under a live pin of its own thread");
            early.Should().BeNull("the outermost call must not return while the close it deferred is still running");
            this.DirectOpen().Should().BeNull("the outermost call returned, so the database is closed");
        }
    }
}
