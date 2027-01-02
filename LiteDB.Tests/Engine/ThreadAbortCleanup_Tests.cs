using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The runtime raises the abort of a thread again at the end of every catch block. What an operation must release or
    /// undo has to be done inside the block.
    /// </summary>
    public class ThreadAbortCleanup_Tests
    {
        [Theory]
        [InlineData("direct")]
        [InlineData("shared")]
        public void Aborted_insert_releases_its_locks_and_saves_nothing(string connection)
        {
            using var file = new TempFile();
            var name = "filename=" + file.Filename + ";connection=" + connection;
            using (var db = new LiteDatabase(name))
            {
                db.Timeout = TimeSpan.FromSeconds(5);
                var rows = db.GetCollection("rows");
                rows.Insert(new BsonDocument { ["_id"] = 1 });

                RunOnThread(() =>
                {
                    Abort(reached => rows.Insert(RowsUntilAborted(reached)));
                    // the same thread would continue in a transaction that was left open
                    rows.Insert(new BsonDocument { ["_id"] = 2 });
                });
                RunOnThread(() => rows.Insert(new BsonDocument { ["_id"] = 3 }));
            }

            using (var db = new LiteDatabase(name))
                db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 2, 3);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Aborted_shared_open_releases_the_mutex(bool whileReading)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
                db.GetCollection("rows").Insert(Enumerable.Range(1, 300).Select(x => new BsonDocument { ["_id"] = x }));

            using var engine = new SharedEngine(new EngineSettings { Filename = file.Filename });
            RunOnThread(() =>
            {
                using var reader = whileReading ? engine.Query("rows", new Query()) : null;
                reader?.Read();
                Abort(reached =>
                {
                    engine.SimulateOpenEngine = () => { WaitForAbort(reached); return null; };
                    engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 1000 } }, BsonAutoId.Int32);
                });
                engine.SimulateOpenEngine = null;

                engine.MutexOwner.IsHeld.Should().BeFalse();
                // while this thread lives: its end would release the mutex as well
                RunOnThread(() =>
                {
                    using var peer = new LiteDatabase("filename=" + file.Filename + ";connection=shared");
                    peer.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2000 });
                });
            });

            engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 3000 } }, BsonAutoId.Int32);
            using (var db = new LiteDatabase("filename=" + file.Filename + ";connection=shared"))
                db.GetCollection("rows").Count().Should().Be(302);
        }

        private static IEnumerable<BsonDocument> RowsUntilAborted(ManualResetEventSlim reached)
        {
            for (var i = 100; i < 105; i++) yield return new BsonDocument { ["_id"] = i };
            WaitForAbort(reached);
        }

        // Sleep is interrupted by an abort on every runtime. The end keeps a missed abort from hanging the tests.
        private static void WaitForAbort(ManualResetEventSlim reached)
        {
            reached.Set();
            for (var i = 0; i < 1500; i++) Thread.Sleep(20);
            throw new TimeoutException("The thread was not aborted.");
        }

        private static void Abort(Action<ManualResetEventSlim> operation)
        {
            using var reached = new ManualResetEventSlim();
#if NETFRAMEWORK
            var target = Thread.CurrentThread;
            var aborter = new Thread(() => { reached.Wait(); target.Abort(); }) { IsBackground = true };
            aborter.Start();
            Action aborted = () =>
            {
                try { operation(reached); }
                catch (ThreadAbortException) { Thread.ResetAbort(); return; }
                throw new InvalidOperationException("The operation was not aborted.");
            };
            aborted();
            aborter.Join();
#else
            using var cancel = new CancellationTokenSource();
            var canceller = new Thread(() => { reached.Wait(); cancel.Cancel(); }) { IsBackground = true };
            canceller.Start();
#pragma warning disable SYSLIB0046 // the only way to abort code on this runtime
            Assert.Throws<OperationCanceledException>(() => System.Runtime.ControlledExecution.Run(() => operation(reached), cancel.Token));
#pragma warning restore SYSLIB0046
            canceller.Join();
#endif
        }

        private static void RunOnThread(Action action)
        {
            Exception error = null;
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true };
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(40)).Should().BeTrue("the locks were released");
            if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
    }
}
