#if DEBUG || TESTING
using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Callers waiting for a connection find its owner thread exited and send the cleanup. One that
    /// is late, because that ownership already ended, must not touch the command of the next owner.
    /// A lost release keeps the gate closed and the OS mutex held for good: every later call of the
    /// connection, its Dispose and every other process would wait without an end.
    /// The late caller arrives before the holder read the next owner's release, and used to
    /// overwrite it, or while the holder performs it, and then its own command was lost.
    /// </summary>
    public class SharedMutexOwnerLostCommand_Tests
    {
        private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(10);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_late_exited_owner_cleanup_does_not_lose_the_next_owners_release(bool performing)
        {
            var name = "LiteDB-lost-" + Guid.NewGuid().ToString("N");
            using var mutex = new Mutex(false, name);
            using var turn = new Mutex(false, Guid.NewGuid().ToString("N"));
            var cleanups = 0;
            var owner = new SharedMutexOwner(mutex, new SharedMutexTurnstile(turn), () => Interlocked.Increment(ref cleanups));

            SendLateCleanup(owner, () => owner.Enter(), performing)().Should().BeTrue("the connection was free once that release completed");

            cleanups.Should().Be(1);
            RunPromptly(() =>
            {
                using var again = new Mutex(false, name);
                again.WaitOne(Prompt).Should().BeTrue("nobody owns the mutex any more");
                again.ReleaseMutex();
            });
            RunPromptly(() =>
            {
                owner.Enter();
                owner.Exit();
                owner.WaitForRelease();
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Dispose_ends_and_frees_the_file_after_a_late_cleanup_of_a_transaction_owner(bool performing)
        {
            var directory = Path.Combine(Path.GetTempPath(), "litedb-lost-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var file = Path.Combine(directory, "test.db");
                var engine = new SharedEngine(new EngineSettings { Filename = file, SharedOneFile = false });
                RunPromptly(() => engine.Insert("docs", new[] { Doc(1) }, BsonAutoId.Int32));

                var lateCallerReturns = SendLateCleanup(engine.MutexOwner, () =>
                {
                    engine.BeginTrans();
                    engine.Insert("docs", new[] { Doc(2) }, BsonAutoId.Int32);
                }, performing);

                RunPromptly(engine.Dispose);
                // Dispose may own the connection when this caller tries: it is then refused, but returns.
                lateCallerReturns();
                RunPromptly(() =>
                {
                    using var other = new SharedEngine(new EngineSettings { Filename = file, SharedOneFile = false });
                    other.Insert("docs", new[] { Doc(3) }, BsonAutoId.Int32);
                    using var reader = other.Query("docs", new Query());
                    reader.ToEnumerable().Select(x => x["_id"].AsInt32).OrderBy(x => x).Should().Equal(new[] { 1, 3 },
                        "committed work is kept and the exited owner never committed");
                });
            }
            finally
            {
                try { Directory.Delete(directory, true); }
                catch (IOException) { /* A failed run still holds the file. */ }
            }
        }

        /// <summary>
        /// A thread exits while it owns the connection. A caller sees that and stalls. The holder's
        /// own poll ends the ownership, the next owner enters and ends, and the caller goes on while
        /// the holder has the next owner's release before it, or in hand if <paramref name="performing"/>.
        /// Returns the check that this caller returns; it tells whether the caller was admitted.
        /// </summary>
        private static Func<bool> SendLateCleanup(SharedMutexOwner owner, Action enter, bool performing)
        {
            // Not disposed: a thread that a failed run leaves behind may still use them.
            var holderStalled = new ManualResetEventSlim();
            var exitThread = new ManualResetEventSlim();
            var saw = new ManualResetEventSlim();
            var goOn = new ManualResetEventSlim();
            var releaseStalled = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            var entered = new ManualResetEventSlim();

            var exited = Start(() =>
            {
                enter();
                entered.Set();
                exitThread.Wait(Prompt);
            });
            entered.Wait(Prompt).Should().BeTrue();
            // The holder must not end the ownership before the caller has seen the exited thread.
            owner.BeforeTakeCommand = () => { holderStalled.Set(); saw.Wait(Prompt); };
            holderStalled.Wait(Prompt).Should().BeTrue();
            exitThread.Set();
            exited.Join(Prompt).Should().BeTrue();

            var admitted = false;
            var wentOn = false;
            var releaseWentOn = false;
            owner.BeforeExitedOwnerSend = () => { saw.Set(); Volatile.Write(ref wentOn, goOn.Wait(Prompt)); };
            var late = Start(() =>
            {
                admitted = owner.TryEnter(out _);
                if (admitted) owner.Exit();
            });
            saw.Wait(Prompt).Should().BeTrue();
            owner.BeforeTakeCommand = null;
            // Until the poll has ended the ownership, the next owner would find the exited thread too, and
            // would stop in the hook meant for the late caller.
            SpinWait.SpinUntil(() => !owner.IsHeld, Prompt).Should().BeTrue();

            RunPromptly(() =>
            {
                owner.Enter();
                Action stall = () => { releaseStalled.Set(); release.Wait(Prompt); Volatile.Write(ref releaseWentOn, true); };
                if (performing) owner.BeforePostedRelease = stall;
                else
                {
                    owner.BeforeTakeCommand = stall;
                    releaseStalled.Wait(Prompt).Should().BeTrue();
                }
                owner.Exit();
                releaseStalled.Wait(Prompt).Should().BeTrue();
            });

            goOn.Set();
            // After the hook nothing contends for the caller's locks, so it blocks only once it has
            // decided: it waits for the release, or, if it sent its command, for the holder. Either
            // way it must get there while the release is stalled; a run that did not may not pass.
            SpinWait.SpinUntil(() => Volatile.Read(ref wentOn) && (late.ThreadState & ThreadState.WaitSleepJoin) != 0, Prompt)
                .Should().BeTrue("the late caller must have passed its check");
            Volatile.Read(ref releaseWentOn).Should().BeFalse("the late caller must come before the release");
            owner.BeforeTakeCommand = owner.BeforePostedRelease = owner.BeforeExitedOwnerSend = null;
            release.Set();

            return () =>
            {
                late.Join(Prompt).Should().BeTrue("neither its command nor the next owner's release may get lost");
                return admitted;
            };
        }

        private static BsonDocument Doc(int id) => new BsonDocument { ["_id"] = id };

        private static Thread Start(Action action)
        {
            var thread = new Thread(() => action()) { IsBackground = true };
            thread.Start();
            return thread;
        }

        private static void RunPromptly(Action action)
        {
            Exception failure = null;
            var thread = Start(() =>
            {
                try { action(); }
                catch (Exception ex) { failure = ex; }
            });
            thread.Join(Prompt).Should().BeTrue("the call must not wait without an end");
            failure.Should().BeNull();
        }
    }
}
#endif
