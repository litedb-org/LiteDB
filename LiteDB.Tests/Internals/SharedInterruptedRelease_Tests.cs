#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Tests.InterruptedWait;

namespace LiteDB.Internals
{
    /// <summary>The Shared part of <see cref="LiteDB.Tests.Engine.InterruptedRelease_Tests"/>.</summary>
    [Collection("DirectProcessHost")]
    public class SharedInterruptedRelease_Tests : IDisposable
    {
        private readonly TempFile _file = new TempFile();

        public void Dispose() => _file.Dispose();

        /// <summary>The engine of a finished call stayed open: it did not see the writes of others and wrote over them.</summary>
        [Fact]
        public void A_commit_closes_the_engine_of_the_call()
        {
            var one = this.Open(oneFile: false);
            var other = this.Open(oneFile: false);
            Insert(one, 1);

            var outcome = Outcome(() =>
            {
                one.BeginTrans().Should().BeTrue();
                Insert(one, 2);
                InterruptedWait interrupted = null;
                one.OwnershipStage = stage =>
                {
                    if (stage != "transaction-claim:running") return;
                    one.OwnershipStage = null;
                    interrupted = Arm(Field(one, "_useLock"));
                };
                one.Commit().Should().BeTrue();
                using (interrupted) interrupted.ReturnedToCaller();
            });

            OnThread(() => Insert(other, 3));
            OnThread(() => Insert(one, 4));
            OnThread(one.Dispose);
            OnThread(other.Dispose);
            this.ColdRows().Should().Equal(1, 2, 3, 4);
            outcome.Should().BeNull("the call finishes and gets its interrupt back");
        }

        /// <summary>Nobody gave the mutex back as long as the interrupted thread lived.</summary>
        [Fact]
        public void A_call_gives_the_mutex_back()
        {
            using var one = this.Open(oneFile: false);
            using var other = this.Open(oneFile: false);
            using var called = new ManualResetEventSlim();
            using var end = new ManualResetEventSlim();
            Exception failure = null;
            var caller = new Thread(() =>
            {
                failure = Record.Exception(() =>
                {
                    InterruptedWait interrupted = null;
                    one.OwnershipStage = stage =>
                    {
                        if (stage != "before-admission") return;
                        one.OwnershipStage = null;
                        interrupted = Arm(Field(one, "_useLock"));
                    };
                    var error = Record.Exception(() => Insert(one, 1));
                    // Whether the call goes on or fails is open.
                    if (error != null) error.Should().BeOfType<ThreadInterruptedException>();
                    Record.Exception(() => Thread.Sleep(1));
                    interrupted.Dispose();
                });
                called.Set();
                end.Wait(Bound);
            }) { IsBackground = true };
            caller.Start();
            called.Wait(Bound).Should().BeTrue();
            failure.Should().BeNull();

            try { OnThread(() => Insert(other, 2)); }
            finally { end.Set(); }
            caller.Join(Bound).Should().BeTrue();
        }

        /// <summary>
        /// The writer request ends when the mutex is already held. An interrupt while its timer stopped replaced
        /// the pin of the call: nobody gave the mutex back as long as the interrupted thread lived.
        /// </summary>
        [OneFileTheory]
        [InlineData("insert")]
        [InlineData("transaction")]
        public void An_interrupt_while_the_writer_request_ends_does_not_keep_the_mutex(string call)
        {
            using var one = this.Open(oneFile: true);
            using var other = this.Open(oneFile: true);
            using var called = new ManualResetEventSlim();
            using var end = new ManualResetEventSlim();
            var interrupts = 0;
            Exception failure = null, after = null;
            var caller = new Thread(() =>
            {
                // As the lock of the runtime's timers does when another thread holds it.
                SharedWriterRequests.RequestStage = stage =>
                {
                    if (stage != "request-retiring" || interrupts++ != 0) return;
                    Thread.CurrentThread.Interrupt();
                    Thread.Sleep(1);
                };
                failure = Record.Exception(() =>
                {
                    if (call == "transaction") one.BeginTrans();
                    Insert(one, 1);
                    if (call == "transaction") one.Commit();
                });
                SharedWriterRequests.RequestStage = null;
                after = Record.Exception(() => Thread.Sleep(1));
                called.Set();
                end.Wait(Bound);
            }) { IsBackground = true };
            caller.Start();
            called.Wait(Bound).Should().BeTrue();

            try { OnThread(() => Insert(other, 2)); }
            finally { end.Set(); }
            caller.Join(Bound).Should().BeTrue();
            interrupts.Should().BeGreaterThan(0);
            // Whether the call goes on or fails is open; the thread learns of its interrupt once.
            (failure ?? after).Should().BeOfType<ThreadInterruptedException>();
        }

        /// <summary>Issue 3218: a waiter that gave up took the mutex later, for nobody.</summary>
        [Theory]
        [InlineData(false, "insert")]
        [InlineData(false, "system")]
        [InlineData(false, "transaction")]
        [InlineData(true, "insert")]
        [InlineData(true, "system")]
        [InlineData(true, "transaction")]
        public void A_waiter_that_gives_up_does_not_take_the_mutex(bool oneFile, string call)
        {
            if (oneFile && !SharedMemoryAuthority.IsPlatformQualified) return;
            using var owner = this.Open(oneFile);
            using var other = this.Open(oneFile);
            Insert(owner, 1);
            Exception given = null;
            var waiter = new Thread(() => given = Record.Exception(() =>
            {
                if (call == "insert") Insert(other, 2);
                else if (call == "transaction") other.BeginTrans();
                else using (var reader = other.Query("$indexes", new Query())) while (reader.Read()) { }
            })) { IsBackground = true };

            OnThread(() =>
            {
                owner.BeginTrans().Should().BeTrue();
                Insert(owner, 3);
                waiter.Start();
                SpinWait.SpinUntil(() => waiter.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Bound).Should().BeTrue();
                waiter.Interrupt();
                waiter.Join(Bound).Should().BeTrue("the wait for another writer can be interrupted");
                owner.Commit().Should().BeTrue();
            });
            given.Should().BeOfType<ThreadInterruptedException>();

            using var next = this.Open(oneFile);
            OnThread(() => Insert(next, 4));
            OnThread(() => Insert(other, 5));
        }

        private SharedEngine Open(bool oneFile) => new SharedEngine(new EngineSettings { Filename = _file.Filename, SharedOneFile = oneFile });

        private static void Insert(ILiteEngine engine, int id) =>
            engine.Insert("rows", new[] { new BsonDocument { ["_id"] = id } }, BsonAutoId.Int32);

        private int[] ColdRows()
        {
            using var db = new LiteDatabase(_file.Filename);
            return db.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).ToArray();
        }
    }
}
#endif
