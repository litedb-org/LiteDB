#pragma warning disable CS0618 // the legacy transaction API is the subject
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A Dispose on another thread rolls back an open transaction. Whoever still uses that transaction must hear
    /// about it: a commit may not answer "false", which reads as "there was nothing to commit".
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public class Issue3212_Tests : IDisposable
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
        private readonly TempFile _file = new TempFile();

        public void Dispose() => _file.Dispose();

        public static IEnumerable<object[]> Calls()
        {
            foreach (var linger in new[] { 0, 1000 })
            foreach (var ended in new[] { false, true })
            foreach (var call in new[] { "commit", "begin", "insert", "checkpoint", "rollback" })
                yield return new object[] { linger, ended, call };
        }

#if DEBUG || TESTING
        [Theory]
        [MemberData(nameof(Calls))]
        public void A_call_while_the_holder_thread_closes_the_connection_is_refused(int linger, bool transactionEnded, string call)
        {
            using (var db = this.OpenShared(linger))
            {
                var connection = ((SharedConnectionLease)Field(db, "_engine")).Engine;
                BeginAndInsert(db.BeginTrans, id => db.GetCollection("rows").Insert(Row(id)));
                using var paused = new ManualResetEventSlim();
                using var called = new ManualResetEventSlim();
                var held = false;
                void Pause()
                {
                    if (paused.IsSet) return;
                    paused.Set();
                    held = called.Wait(Bound);
                }
                if (transactionEnded) SharedOwnershipEvents.Releasing = _ => Pause();
                else connection.OwnershipStage = stage => { if (stage == "before-tenure-close") Pause(); };
                try
                {
                    var closing = OnAnotherThread(connection.Dispose);
                    paused.Wait(Bound).Should().BeTrue("the holder thread closes the connection");

                    if (call == "rollback") connection.Rollback().Should().BeFalse("rolling back nothing is safe, also in a catch block");
                    // The other calls wait for the mutex or are refused before that; only a completion never waits.
                    if (call != "rollback" && call != "commit") called.Set();
                    if (call != "rollback")
                    {
                        connection.Invoking(c => Run(c, call)).Should().Throw<ObjectDisposedException>();
                        connection.Invoking(c => c.Commit()).Should().Throw<ObjectDisposedException>("its writes are gone");
                    }

                    called.Set();
                    closing.Wait(Bound).Should().BeTrue();
                    held.Should().BeTrue();
                    connection.Invoking(c => c.Commit()).Should().Throw<ObjectDisposedException>("a second attempt gets the same answer");
                }
                finally
                {
                    called.Set();
                    SharedOwnershipEvents.Releasing = null;
                }
            }
            this.OnlyTheFirstRowIsSaved();
        }

        [Fact]
        public void A_commit_that_was_admitted_before_the_database_closed_is_refused()
        {
            using (var db = this.OpenShared(1000))
            {
                BeginAndInsert(db.BeginTrans, id => db.GetCollection("rows").Insert(Row(id)));
                var caller = Thread.CurrentThread;
                using var ended = new ManualResetEventSlim();
                using var called = new ManualResetEventSlim();
                Task closing = null;
                SharedOwnershipEvents.Releasing = _ =>
                {
                    if (ended.IsSet) return;
                    ended.Set();
                    called.Wait(Bound);
                };
                SharedConnectionLease.LeaseStage = (stage, _) =>
                {
                    if (stage != "call-admitted" || Thread.CurrentThread != caller) return;
                    SharedConnectionLease.LeaseStage = null;
                    closing = OnAnotherThread(db.Dispose);
                    ended.Wait(Bound).Should().BeTrue();
                };
                try
                {
                    db.Invoking(d => d.Commit()).Should().Throw<ObjectDisposedException>();
                }
                finally
                {
                    called.Set();
                    SharedConnectionLease.LeaseStage = null;
                    SharedOwnershipEvents.Releasing = null;
                }
                closing.Wait(Bound).Should().BeTrue();
                db.Invoking(d => d.Commit()).Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            }
            this.OnlyTheFirstRowIsSaved();
        }
#endif

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_handle_that_a_closed_connection_took_away_cannot_commit(bool shared)
        {
            using (var db = shared ? this.OpenShared(0) : new LiteDatabase(_file.Filename))
            {
                db.GetCollection("rows").Insert(Row(1));
                var handle = db.BeginTransaction();
                handle.GetCollection("rows").Insert(Row(2));
                var engine = (IDisposable)Field(db, "_engine");

                OnAnotherThread(engine.Dispose).Wait(Bound).Should().BeTrue();

                handle.Invoking(h => h.Commit()).Should().Throw<Exception>();
                handle.State.Should().NotBe(LiteTransactionState.Committed);
                handle.Invoking(h => h.Commit()).Should().Throw<Exception>("a second attempt gets no other answer");
            }
            this.OnlyTheFirstRowIsSaved();
        }

        /// <summary>
        /// A closing Direct engine ends its ordinary transactions first and then waits for its handle calls. A
        /// thread that used another engine of the file meanwhile has forgotten the ended transaction.
        /// </summary>
        [Theory]
        [InlineData("commit", false)]
        [InlineData("commit", true)]
        [InlineData("insert", false)]
        [InlineData("begin", false)]
        public void A_direct_engine_that_waits_for_a_handle_call_refuses_ordinary_calls(string call, bool otherTransaction)
        {
            using (var sibling = this.OpenDirect())
            using (var engine = this.OpenDirect())
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                BeginAndInsert(engine.BeginTrans, id => engine.Insert("rows", new[] { Row(id) }, BsonAutoId.Int32));
                using var inHandleCall = new ManualResetEventSlim();
                using var finish = new ManualResetEventSlim();
                IEnumerable<BsonDocument> Documents()
                {
                    inHandleCall.Set();
                    finish.Wait(Bound);
                    yield return Row(100);
                }
                var handleCall = OnAnotherThread(() =>
                {
                    using var handle = db.BeginTransaction();
                    handle.GetCollection("other").Insert(Documents());
                });
                inHandleCall.Wait(Bound).Should().BeTrue();
                var closing = OnAnotherThread(engine.Dispose);
                try
                {
                    // Until the transaction has been ended, the other engine refuses this thread.
                    SpinWait.SpinUntil(() => Record.Exception(() => sibling.BeginTrans()) == null, Bound).Should().BeTrue();
                    if (!otherTransaction) sibling.Rollback().Should().BeTrue();
                    closing.IsCompleted.Should().BeFalse("the handle call is still running");

                    CutOff(() => Run(engine, call));
                    CutOff(() => engine.Commit());
                }
                finally
                {
                    finish.Set();
                }
                closing.Wait(Bound).Should().BeTrue();
                // The running call may still succeed; only its handle is rolled back, by either thread.
                Record.Exception(() => handleCall.Wait(Bound));
                handleCall.IsCompleted.Should().BeTrue();
                CutOff(() => engine.Commit());
                if (otherTransaction) sibling.Rollback().Should().BeTrue();
            }
            this.OnlyTheFirstRowIsSaved();
        }

        private static void Run(ILiteEngine engine, string call)
        {
            if (call == "commit") engine.Commit();
            if (call == "begin") engine.BeginTrans();
            if (call == "checkpoint") engine.Checkpoint();
            if (call == "insert") engine.Insert("rows", new[] { Row(3) }, BsonAutoId.Int32);
        }

        private static void BeginAndInsert(Func<bool> begin, Action<int> insert)
        {
            insert(1);
            begin().Should().BeTrue();
            insert(2);
        }

        private void OnlyTheFirstRowIsSaved()
        {
            LiteDatabase.ReleaseAllIdle();
            using var cold = new LiteDatabase(_file.Filename);
            cold.GetCollection("rows").FindAll().Should().ContainSingle().Which["_id"].AsInt32.Should().Be(1);
            cold.GetCollectionNames().Should().Equal("rows");
        }

        private LiteDatabase OpenShared(int linger) =>
            new LiteDatabase($"filename={_file.Filename};connection=shared;shared linger={linger}");

        private LiteEngine OpenDirect() => new LiteEngine(new EngineSettings { Filename = _file.Filename });

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id };

        private static void CutOff(Action call) =>
            call.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);

        private static Task OnAnotherThread(Action action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    }
}
