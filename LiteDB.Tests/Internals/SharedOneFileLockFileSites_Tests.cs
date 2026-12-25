#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    /// <summary>
    /// #3163 on the phase-3 acquisitions of the database mutex that #3163 itself does not reach:
    /// the turnstile's budgeted and cancellable waits and the mapped final close. A peer holding
    /// <c>&lt;database&gt;-lock</c> through its own <see cref="SharedLockFile"/> is the in-process
    /// model of a process whose named mutex lives in another store.
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileLockFileSites_Tests
    {
        private static readonly bool Windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        private static bool FreeForAnotherThread(Mutex mutex)
        {
            var free = false;
            var probe = new Thread(() =>
            {
                try { free = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { free = true; }
                if (free) mutex.ReleaseMutex();
            });
            probe.Start();
            probe.Join();
            return free;
        }

        [Fact]
        public void Budgeted_and_cancellable_turnstile_waits_give_the_mutex_back_while_another_domain_keeps_the_lock_file()
        {
            if (Windows) return;
            using var files = new SharedOneFilePublicationFixture();
            var path = SharedLockFile.PathFor(files.Filename);
            var name = "LiteDB.Tests.LockFileSites." + Guid.NewGuid().ToString("N");
            using var main = new Mutex(false, name);
            using var turn = new Mutex(false, name + ".Turn");
            var turnstile = new SharedMutexTurnstile(turn, new SharedLockFile(path));
            var peer = new SharedLockFile(path);
            peer.Enter(block: true).Should().BeTrue();
            try
            {
                var waited = Stopwatch.StartNew();
                turnstile.TryWait(main, TimeSpan.FromMilliseconds(300)).Should().BeFalse("the other domain holds the lock file");
                waited.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(250), "the lock file gets the rest of the budget");
                FreeForAnotherThread(main).Should().BeTrue("a timed-out lock gives the named mutex back");
                turnstile.File.IsHeld.Should().BeFalse();

                var cancelled = 0;
                var wait = Task.Run(() => turnstile.WaitCancellable(main, () => Volatile.Read(ref cancelled) != 0));
                wait.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("the cancellable wait waits for the lock file too");
                Volatile.Write(ref cancelled, 1);
                Action completed = () => wait.Wait(TimeSpan.FromSeconds(10));
                completed.Should().Throw<ObjectDisposedException>();
                FreeForAnotherThread(main).Should().BeTrue("a cancelled lock wait gives the named mutex back");
                turnstile.File.IsHeld.Should().BeFalse();
            }
            finally { peer.Exit(); }

            turnstile.TryWait(main, TimeSpan.FromSeconds(5)).Should().BeTrue();
            turnstile.File.IsHeld.Should().BeTrue();
            new SharedLockFile(path).Enter(block: false).Should().BeFalse("the owner holds the lock file with the mutex");
            turnstile.Release(main);
            turnstile.File.IsHeld.Should().BeFalse();
            FreeForAnotherThread(main).Should().BeTrue();
        }

        // Phase 4's combined wait (handle owner, pin and scope): one transaction budget and one begin
        // token cover the turnstile, the named mutex and the lock file. A budget that runs out, or a
        // begin that is cancelled, while another domain keeps the lock file ends the wait and gives
        // the named mutex back. r-stack-refresh3 mutant M1 (the lock-file slice ignores the budget)
        // survived every other test; it blocks here until the peer lets go.
        [Fact]
        public void Transaction_budget_and_begin_token_end_the_combined_wait_while_another_domain_keeps_the_lock_file()
        {
            if (Windows) return;
            using var files = new SharedOneFilePublicationFixture();
            var path = SharedLockFile.PathFor(files.Filename);
            var name = "LiteDB.Tests.LockFileBudget." + Guid.NewGuid().ToString("N");
            using var main = new Mutex(false, name);
            using var turn = new Mutex(false, name + ".Turn");
            var turnstile = new SharedMutexTurnstile(turn, new SharedLockFile(path));
            var peer = new SharedLockFile(path);
            peer.Enter(block: true).Should().BeTrue();
            try
            {
                var clock = Stopwatch.StartNew();
                var budget = Task.Run(() => turnstile.Wait(main, TimeSpan.FromMilliseconds(300)));
                Action waitBudget = () => budget.Wait(TimeSpan.FromSeconds(10));
                waitBudget.Should().Throw<LiteException>("the transaction budget ends the lock-file wait");
                clock.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(250), "the lock file gets the rest of the budget");
                FreeForAnotherThread(main).Should().BeTrue("a budget timeout gives the named mutex back");
                turnstile.File.IsHeld.Should().BeFalse();

                using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
                {
                    var begin = Task.Run(() => turnstile.WaitCancellable(main, null, cts.Token));
                    Action waitBegin = () => begin.Wait(TimeSpan.FromSeconds(10));
                    waitBegin.Should().Throw<Exception>("a cancelled begin ends the lock-file wait");
                    begin.IsCompleted.Should().BeTrue();
                }
                FreeForAnotherThread(main).Should().BeTrue("a cancelled begin gives the named mutex back");
                turnstile.File.IsHeld.Should().BeFalse();
            }
            finally { peer.Exit(); }

            turnstile.Wait(main, TimeSpan.FromSeconds(5));
            turnstile.File.IsHeld.Should().BeTrue();
            turnstile.Release(main);
            turnstile.File.IsHeld.Should().BeFalse();
            FreeForAnotherThread(main).Should().BeTrue();
        }

        [OneFileFact]
        public void Final_close_leaves_the_map_to_the_next_opener_while_another_domain_keeps_the_lock_file()
        {
            if (Windows) return;
            using var files = new SharedOneFilePublicationFixture();
            var engine = new SharedEngine(files.Settings);
            var stages = new ConcurrentQueue<string>();
            var peer = new SharedLockFile(SharedLockFile.PathFor(files.Filename));
            try
            {
                using (var db = new LiteDatabase(engine, disposeOnClose: false))
                    db.GetCollection("docs").Update(Row(1, 11)).Should().BeTrue();
                // An idle core retains its tenure; a request hands main (and the lock file) back, as
                // SharedOneFilePublicationFixture.Quiet does. Then only the final close still needs it.
                using (engine.MappedReaderTable.Authority.Requests.Enter())
                {
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (!peer.Enter(block: false))
                    {
                        DateTime.UtcNow.Should().BeBefore(deadline, "the requested tenure returns main and the lock file");
                        Thread.Sleep(10);
                    }
                }
                SharedMemoryFinalClose.FinalCloseStage = stages.Enqueue;
                var close = Task.Run(engine.Dispose);
                close.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the final close gives up within its 2 s budget");
            }
            finally
            {
                SharedMemoryFinalClose.FinalCloseStage = null;
                if (peer.IsHeld) peer.Exit();
                engine.Dispose();
            }
            stages.Should().Contain("exclusive");
            stages.Should().NotContain("main", "the other domain's lock file excludes the final close like its mutex would");
            stages.Should().NotContain("retired");

            using var cold = new LiteDatabase(files.Filename);
            cold.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, 11));
        }
    }
}
#endif
