using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// A Rebuild waits for a transaction, and a Dispose ends both (D-38). It refuses the Rebuild before anything else:
    /// otherwise the Rebuild runs as soon as the transactions are gone, and whoever waits behind it holds up the Dispose.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class DisposeBesideRebuild_Tests
    {
        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id };

        private static Thread Start(Action action)
        {
            var thread = new Thread(() => action());
            thread.Start();
            return thread;
        }

        private static void ShouldBeRefused(Exception rebuild) =>
            rebuild.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);

        [Fact]
        public void A_rebuild_that_waits_for_an_idle_transaction_handle_is_refused()
        {
            using var file = new TempFile();
            var db = new LiteDatabase(file.Filename);
            db.Timeout = TimeSpan.FromSeconds(20);
            db.GetCollection("a").Insert(Row(1));
            db.BeginTransaction().GetCollection("a").Insert(Row(2));
            Exception refused = null;
            var rebuild = Start(() => refused = Record.Exception(() => db.Rebuild()));
            Thread.Sleep(400);
            db.Dispose();
            rebuild.Join();
            ShouldBeRefused(refused);
            using var again = new LiteDatabase(file.Filename);
            again.GetCollection("a").Count().Should().Be(1);
        }

        /// <summary>The input of a handle's call waits for a thread whose read waits behind the Rebuild.</summary>
        [Fact]
        public void Dispose_does_not_wait_for_a_handle_call_that_the_rebuild_blocks()
        {
            using var file = new TempFile();
            var db = new LiteDatabase(file.Filename);
            db.Timeout = TimeSpan.FromSeconds(20);
            db.GetCollection("a").Insert(Row(1));
            using var inside = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            IEnumerable<BsonDocument> Input()
            {
                yield return Row(2);
                inside.Set();
                go.Wait();
                Start(() => Record.Exception(() => db.GetCollection("b").FindById(1))).Join();
                yield return Row(3);
            }
            var call = Start(() => Record.Exception(() =>
            {
                using var transaction = db.BeginTransaction();
                transaction.GetCollection("a").Insert(Input());
                transaction.Commit();
            }));
            inside.Wait();
            Exception refused = null;
            var rebuild = Start(() => refused = Record.Exception(() => db.Rebuild()));
            Thread.Sleep(400);
            go.Set();
            Thread.Sleep(400);
            var clock = Stopwatch.StartNew();
            db.Dispose();
            var waited = clock.Elapsed;
            rebuild.Join();
            call.Join();
            waited.Should().BeLessThan(TimeSpan.FromSeconds(8), "it gives up on a call after 10 seconds");
            ShouldBeRefused(refused);
        }

        /// <summary>A database on an engine that the application uses itself: its half transaction ends with the Dispose.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Dispose_saves_no_half_transaction_of_an_engine_beside_it(bool rebuild)
        {
            using var file = new TempFile();
            var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            var db = new LiteDatabase(engine);
            db.Timeout = TimeSpan.FromSeconds(10);
            engine.Insert("a", new[] { Row(1) }, BsonAutoId.Int32);
            db.BeginTransaction().GetCollection("h").Insert(Row(1));
            using var begun = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            using var done = new ManualResetEventSlim();
            var user = Start(() =>
            {
                engine.BeginTrans();
                engine.Insert("a", new[] { Row(1000) }, BsonAutoId.Int32);
                begun.Set();
                go.Wait();
                Record.Exception(() => engine.Insert("a", new[] { Row(1001) }, BsonAutoId.Int32));
                Record.Exception(() => engine.Commit());
                done.Set();
            });
            begun.Wait();
            Thread rebuilding = null;
            try
            {
                if (rebuild)
                {
                    DirectProcessHost.BeforeMaintenanceRelease = path =>
                    {
                        if (Path.GetFileName(path) != Path.GetFileName(file.Filename)) return;
                        go.Set();
                        done.Wait(5000);
                    };
                    rebuilding = Start(() => Record.Exception(() => engine.Rebuild(null)));
                    Thread.Sleep(300);
                }
                db.Dispose();
                go.Set();
                rebuilding?.Join();
                user.Join();
            }
            finally { DirectProcessHost.BeforeMaintenanceRelease = null; }
            using var again = new LiteDatabase(file.Filename);
            var rows = again.GetCollection("a");
            (rows.FindById(1001) != null).Should().Be(rows.FindById(1000) != null);
        }

        /// <summary>
        /// The application has disposed the engine of the second database, so that has no part in the file any more. The
        /// Dispose of the database around it must not refuse the Rebuild of the first.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_late_dispose_of_another_database_leaves_the_rebuild_alone(bool handle)
        {
            using var file = new TempFile();
            using var first = new LiteDatabase(file.Filename);
            first.Timeout = TimeSpan.FromSeconds(20);
            first.GetCollection("a").Insert(Row(1));
            var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            var second = new LiteDatabase(engine);
            if (handle) second.BeginTransaction().GetCollection("b").Insert(Row(1));
            engine.Dispose();
            using var ready = new ManualResetEventSlim();
            using var end = new ManualResetEventSlim();
            var user = Start(() => { first.BeginTrans(); first.GetCollection("a").Insert(Row(2)); ready.Set(); end.Wait(); first.Commit(); });
            ready.Wait();
            Exception error = null;
            var rebuild = Start(() => error = Record.Exception(() => first.Rebuild()));
            Thread.Sleep(400);
            Record.Exception(() => second.Dispose());
            Thread.Sleep(200);
            end.Set();
            user.Join();
            rebuild.Join();
            error.Should().BeNull();
            first.GetCollection("a").Count().Should().Be(2);
        }

        /// <summary>An engine that the application uses itself, with an open handle.</summary>
        [Fact]
        public void Disposing_the_engine_refuses_its_rebuild()
        {
            using var file = new TempFile();
            var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            var db = new LiteDatabase(engine, null, false);
            db.Timeout = TimeSpan.FromSeconds(20);
            db.GetCollection("a").Insert(Row(1));
            db.BeginTransaction().GetCollection("a").Insert(Row(2));
            Exception refused = null;
            var rebuild = Start(() => refused = Record.Exception(() => engine.Rebuild(null)));
            Thread.Sleep(400);
            engine.Dispose();
            rebuild.Join();
            ShouldBeRefused(refused);
        }

        /// <summary>The refusal ends with the Rebuild that it was for: the engine of the file can live on.</summary>
        [Fact]
        public void The_next_rebuild_waits_again()
        {
            using var file = new TempFile();
            using var first = new LiteEngine(new EngineSettings { Filename = file.Filename });
            first.Pragma("TIMEOUT", 5);
            first.Insert("a", new[] { Row(1) }, BsonAutoId.Int32);
            object Field(string name) => typeof(LiteEngine).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(first);
            using (var ready = new ManualResetEventSlim())
            using (var end = new ManualResetEventSlim())
            {
                var idle = Start(() => { first.BeginTrans(); ready.Set(); end.Wait(); first.Rollback(); });
                ready.Wait();
                Exception refused = null;
                var rebuild = Start(() => refused = Record.Exception(() => first.Rebuild(null)));
                Thread.Sleep(200);
                ((DirectProcessHost)Field("_host")).BeginDispose((DirectFacadeLifetime)Field("_lifetime"));
                rebuild.Join();
                end.Set();
                idle.Join();
                ShouldBeRefused(refused);
            }
            using var second = new LiteEngine(new EngineSettings { Filename = file.Filename });
            first.Dispose();
            using var begun = new ManualResetEventSlim();
            var soon = Start(() => { second.BeginTrans(); begun.Set(); Thread.Sleep(500); second.Rollback(); });
            begun.Wait();
            second.Rebuild(null);
            soon.Join();
        }

        /// <summary>
        /// The Dispose has begun to close the log: a sync that fails now could not write its frames again. The checkpoint
        /// that a commit asks for is only left out, because the commit is saved.
        /// </summary>
        [Fact]
        public void No_checkpoint_runs_beside_the_close_of_an_engine()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, BypassDirectHost = true });
            engine.Pragma("CHECKPOINT", 0);
            engine.Insert("a", new[] { Row(1) }, BsonAutoId.Int32);
            object Field(string name) => typeof(LiteEngine).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
            var state = (EngineState)Field("_state");
            var log = (WalIndexService)Field("_walIndex");
            state.Disposed = true;
            try
            {
                ShouldBeRefused(Record.Exception(() => log.Checkpoint()));
                log.TryAutoCheckpoint().Should().Be(0);
            }
            finally { state.Disposed = false; }
            log.Checkpoint().Should().BeGreaterThan(0);
        }
    }
}
