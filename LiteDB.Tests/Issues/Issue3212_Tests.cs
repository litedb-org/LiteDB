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
            foreach (var mode in new[] { "default", "default without linger", "two-file", "two-file with reader" })
            foreach (var ended in new[] { false, true })
            foreach (var call in new[] { "commit", "begin", "insert", "checkpoint", "rollback" })
                yield return new object[] { mode, ended, call };
        }

#if DEBUG || TESTING
        /// <summary>
        /// In one-file mode a holder thread owns the mutex for the transaction and closes the connection. In
        /// two-file mode, the only one of .NET Framework and 32-bit processes, the thread of the transaction owns
        /// it, and the disposing thread closes. There is a holder only if the transaction begins shortly after a
        /// write beside an open reader.
        /// </summary>
        [Theory]
        [MemberData(nameof(Calls))]
        public void A_call_while_another_thread_closes_the_connection_is_refused(string mode, bool transactionEnded, string call)
        {
            var twoFile = mode.StartsWith("two-file");
            using (var db = this.OpenShared(mode == "default" ? 1000 : 0, twoFile))
            {
                var connection = ((SharedConnectionLease)Field(db, "_engine")).Engine;
                var first = new BsonDocument { ["_id"] = 1, ["payload"] = new byte[200_000] };
                db.GetCollection("rows").Insert(first);
                using var reader = mode == "two-file with reader" ? connection.Query("rows", new Query()) : null;
                connection.PinIdleLimit = Bound;
                if (reader != null) db.GetCollection("rows").Update(first);
                db.BeginTrans().Should().BeTrue();
                db.GetCollection("rows").Insert(Row(2));
                var holder = connection.Pin != null;
                if (twoFile) holder.Should().Be(reader != null);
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
                else connection.OwnershipStage = stage =>
                {
                    if (stage == (holder ? "before-tenure-close" : "before-connection-close")) Pause();
                };
                try
                {
                    var closing = OnAnotherThread(connection.Dispose);
                    paused.Wait(Bound).Should().BeTrue("the other thread closes the connection");

                    if (call == "rollback") connection.Rollback().Should().BeFalse("rolling back nothing is safe, also in a catch block");
                    // A completion never waits. The other calls wait for the mutex, unless this thread still owns it.
                    if (call != "rollback" && call != "commit" && (holder || transactionEnded)) called.Set();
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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_commit_that_was_admitted_before_the_database_closed_is_refused(bool twoFile)
        {
            using (var db = this.OpenShared(1000, twoFile))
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
        /// <summary>
        /// A rollback that a Dispose has overtaken answers "false" while the Dispose still ends the transaction. Until
        /// it returns, the thread owns that transaction and other databases refuse it; from then on none may.
        /// </summary>
        [Theory]
        [InlineData("default")]
        [InlineData("default without linger")]
        [InlineData("two-file")]
        public void After_an_overtaken_rollback_the_thread_is_free_once_Dispose_has_returned(string mode)
        {
            var twoFile = mode == "two-file";
            var linger = mode == "default" ? 1000 : 0;
            using (var other = this.OpenShared(linger, twoFile))
            using (var db = this.OpenShared(linger, twoFile))
            {
                BeginAndInsert(db.BeginTrans, id => db.GetCollection("rows").Insert(Row(id)));
                var caller = Thread.CurrentThread;
                var connection = ((SharedConnectionLease)Field(db, "_engine")).Engine;
                using var ending = new ManualResetEventSlim();
                using var resume = new ManualResetEventSlim();
                var stage = connection.Pin != null ? "before-tenure-close" : "before-connection-close";
                connection.OwnershipStage = reached =>
                {
                    if (reached != stage || ending.IsSet) return;
                    ending.Set();
                    resume.Wait(Bound);
                };
                Task closing = null;
                SharedConnectionLease.LeaseStage = (reached, _) =>
                {
                    if (reached != "call-admitted" || Thread.CurrentThread != caller) return;
                    SharedConnectionLease.LeaseStage = null;
                    closing = OnAnotherThread(db.Dispose);
                    ending.Wait(Bound).Should().BeTrue();
                };
                try
                {
                    db.Rollback().Should().BeFalse("the other thread ends the transaction");
                    closing.IsCompleted.Should().BeFalse();
                    other.Invoking(o => o.GetCollection("rows").Insert(Row(3))).Should().Throw<LiteException>()
                        .WithMessage("Another LiteDB facade owns an explicit transaction on this thread*");
                    if (!twoFile)
                        other.Invoking(o => o.GetCollection("rows").FindById(1)).Should().Throw<InvalidOperationException>()
                            .WithMessage("Another connection (Shared facade) owns the writable transaction on this thread*");
                }
                finally
                {
                    resume.Set();
                    SharedConnectionLease.LeaseStage = null;
                }
                closing.Wait(Bound).Should().BeTrue();

                other.GetCollection("rows").FindById(1)["_id"].AsInt32.Should().Be(1);
                other.BeginTrans().Should().BeTrue();
                other.GetCollection("rows").Insert(Row(3));
                other.Rollback().Should().BeTrue();
            }
            this.OnlyTheFirstRowIsSaved();
        }
#endif

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void A_handle_that_a_closed_connection_took_away_cannot_commit(bool shared, bool twoFile)
        {
            using (var db = shared ? this.OpenShared(0, twoFile) : new LiteDatabase(_file.Filename))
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

        /// <summary>The mode of this platform by default, or two-file mode, which every platform has.</summary>
        private LiteDatabase OpenShared(int linger, bool twoFile) => new LiteDatabase(
            $"filename={_file.Filename};connection=shared;shared linger={linger}" + (twoFile ? ";shared one file=false" : ""));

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
