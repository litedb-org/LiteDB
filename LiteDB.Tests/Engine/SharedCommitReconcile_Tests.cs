using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    // Phase-4 review item (SharedEngine.Transactions.cs:114): CompleteTransaction re-read
    // _engine after the inner Commit/Rollback. A retained in-transaction result released on
    // another thread can reconcile in that window and close the core (_engine = null), so a
    // commit that was already durable threw NullReferenceException to its caller.
    [Collection(nameof(SharedAbandonedReaderCollection))]
    public class SharedCommitReconcile_Tests
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

#if NET8_0_OR_GREATER
        // Control: one-file keeps the core open through its pin, so this passed before the fix too.
        [OneFileTheory]
        [InlineData(true, true)]
        public void Mapped_Result_released_inside_the_completion_window_does_not_fail_a_durable_completion(bool oneFile, bool commit) =>
            Result_released_inside_the_completion_window_does_not_fail_a_durable_completion(oneFile, commit);
#endif

        [Theory]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public void Result_released_inside_the_completion_window_does_not_fail_a_durable_completion(bool oneFile, bool commit)
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file.Filename);
            var engine = new SharedEngine(new EngineSettings { Filename = file.Filename, SharedOneFile = oneFile });
            Exception completion = null, release = null;
            var owner = Thread.CurrentThread;
            var completed = false;
            var released = false;
            try
            {
                engine.BeginTrans().Should().BeTrue();
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                var reader = engine.Query("docs", new Query());
                reader.Read().Should().BeTrue();

                // Park the result's release between its cursor release and its reconcile:
                // the reconcile takes the facade's _useLock, held here (the owner's own
                // completion re-enters it on this thread). Right after the inner transaction
                // exits (inside Commit/Rollback), free the lock and let the reconcile run;
                // it can close the core (_engine = null) before the completion returns.
                var core = (LiteEngine)typeof(SharedEngine).GetField("_engine", Any).GetValue(engine);
                var monitor = (TransactionMonitor)typeof(LiteEngine).GetField("_monitor", Any).GetValue(core);
                var transaction = monitor.GetTransactionsSnapshot().Single(t => t.OpenCursorCount > 0);
                var useLock = typeof(SharedEngine).GetField("_useLock", Any).GetValue(engine);
                var locked = true;
                Monitor.Enter(useLock);
                Thread releaser = null;
                try
                {
                    releaser = new Thread(() =>
                    {
                        try { reader.Dispose(); }
                        catch (Exception ex) { release = ex; }
                    }) { IsBackground = true };
                    releaser.Start();
                    var deadline = DateTime.UtcNow.AddSeconds(30);
                    while (transaction.OpenCursorCount != 0 && DateTime.UtcNow < deadline) Thread.Sleep(1);
                    transaction.OpenCursorCount.Should().Be(0, "the release drops its cursor before reconciling");
                    var once = 0;
                    monitor.AfterTransactionExit = () =>
                    {
                        if (!ReferenceEquals(Thread.CurrentThread, owner) || Interlocked.Exchange(ref once, 1) != 0) return;
                        Monitor.Exit(useLock);
                        locked = false;
                        released = releaser.Join(TimeSpan.FromSeconds(30));
                    };
                    try { completed = commit ? engine.Commit() : engine.Rollback(); }
                    catch (Exception ex) { completion = ex; }
                    monitor.AfterTransactionExit = null;
                }
                finally
                {
                    if (locked) Monitor.Exit(useLock);
                    // Cleanup only: a release outside the window does not count as released.
                    if (!released) releaser?.Join(TimeSpan.FromSeconds(30));
                }
            }
            finally { engine.Dispose(); }

            released.Should().BeTrue("the result release must reconcile inside the completion window");
            release.Should().BeNull();
            completion.Should().BeNull("the completion already took effect; the caller must not see a failure");
            completed.Should().BeTrue();
            for (var pass = 0; pass < 2; pass++)
            {
                using var reopened = new LiteDatabase(file.Filename);
                reopened.GetCollection("other").Count().Should().Be(commit ? 1 : 0);
                reopened.GetCollection("docs").Count().Should().Be(160);
            }
        }
    }
}
