#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S7 (design v2.3 section 8 and rule 4 of 6.2): phase 4 transaction handles and
    /// connection reuse. An open or abandoned handle keeps its connection from parking; a database whose handles
    /// could not be settled still releases its connection, for real; nothing of a handle reaches an adopter.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerHandles_Tests : SharedLingerExclusiveFixture
    {
        public SharedLingerHandles_Tests(ITestOutputHelper output) : base(output) { }

        public override void Dispose()
        {
            EngineState.SimulateProcessCrash = null;
            base.Dispose();
        }

        private static SharedConnectionLease Lease(LiteDatabase db) => DatabaseEngine.Lease(db);

        // Throws once at a phase 4 handle release stage, on this thread or its database close owner.
        private static void FailAt(string stage, Exception injected)
        {
            var thread = Thread.CurrentThread;
            var fired = 0;
            EngineState.SimulateProcessCrash = at =>
            {
                // Database close settles its handles on a close owner thread (AS2-INPROC-03).
                var closing = ReferenceEquals(Thread.CurrentThread, thread) || Thread.CurrentThread.Name == "LiteDB transaction handle close";
                if (at == stage && closing && Interlocked.Exchange(ref fired, 1) == 0) throw injected;
            };
        }

        // Section 8: a handle holds a pin, so its participant is in use, not idle, for the handle's whole life.
        [OneFileFact]
        public void Open_handle_keeps_participant_active()
        {
            Seed();
            using var db = new LiteDatabase(Connection(Lingering));
            var engine = Engine(db);
            var table = engine.MappedReaderTable;
            using var tx = db.BeginTransaction();
            tx.GetCollection("docs").Insert(Row(2));
            table.IdleUntilWord.Should().Be(0, "a participant with an open handle is not idle");
            table.Idle.Should().BeFalse();
            LiteDatabase.ReleaseIdle(Filename);
            table.Closed.Should().BeFalse("ReleaseIdle closes only idle participants");
            engine.Disposed.Should().BeFalse();
            var result = Requester().Do("direct");
            Report(result);
            result.Ok.Should().BeFalse(result.Line);
            result.Outcome.Should().Be("in-use", "a process with an open handle is in use");
            result.Increments.Should().Be(0, "a process in use is never asked to leave");
            result.Milliseconds.Should().BeLessThan(2000, "refused at once");
            tx.GetCollection("docs").Insert(Row(3));
            tx.Commit();
            Docs(db).Should().Equal("1=saved", "2=saved", "3=saved");
        }

        // Section 8: Dispose rolls the open handle back, checkpoints, and only then parks; the adopter sees neither
        // the handle's writes nor the handle itself.
        [OneFileFact]
        public void Dispose_with_open_handle_rolls_back_then_parks()
        {
            Seed();
            SharedEngine first;
            ILiteTransaction kept;
            ILiteCollection<BsonDocument> keptRows;
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                first = Engine(db);
                kept = db.BeginTransaction();
                keptRows = kept.GetCollection("docs");
                keptRows.Insert(Row(2, new string('h', 20000)));
            }
            kept.State.Should().Be(LiteTransactionState.RolledBack);
            LogEmpty.Should().BeTrue("the idle checkpoint ran before the connection parked");
            first.Parked.Should().BeTrue("the rolled-back handle left the connection quiescent");
            using var reopened = new LiteDatabase(Connection(Lingering));
            Engine(reopened).Should().BeSameAs(first, "the reopen adopted the parked connection");
            Docs(reopened).Should().Equal("1=saved");
            // The kept handle of the disposed database never reaches the adopted connection.
            ((Action)(() => keptRows.Insert(Row(4)))).Should().Throw<Exception>();
            ((Action)(() => kept.Commit())).Should().Throw<Exception>();
            using (var tx = reopened.BeginTransaction())
            {
                tx.GetCollection("docs").Insert(Row(5));
                tx.Commit();
            }
            Docs(reopened).Should().Equal("1=saved", "5=saved");
        }

        // Section 8: a handle on an adopted connection starts its own tenure; its commit survives a kill.
        [OneFileFact]
        public void Handle_on_adopted_connection_commits_and_recovers()
        {
            Seed();
            var peer = StartPeer(Lingering);
            peer.Do("open");
            var number = peer.Do("engine");
            peer.Do("read").Should().Be("read:1");
            peer.Do("close").Should().Be("closed:0");
            peer.Do("open");
            peer.Do("engine").Should().Be(number, "the reopen in the child adopted its parked connection");
            peer.Do("handle:7");
            peer.Kill();
            DocsNow().Should().Equal("1=saved", "7=handle");
        }

        // Section 8, D8: a fault while Dispose settles the handles surfaces, and the connection is still disposed,
        // for real: it is never parked, its participant is released, and a reopen constructs a fresh connection.
        //  - "rollback-write": the rollback's write fails, which stops the handle's engine.
        //  - "after-release": the handle's release throws after it gave everything back, so the connection is
        //    clean, and only the failed close keeps it from parking.
        [OneFileTheory]
        [InlineData("rollback-write")]
        [InlineData("after-release")]
        public void Failed_handle_close_releases_the_participant(string fault)
        {
            Seed();
            var db = new LiteDatabase(Connection(Lingering));
            var engine = Engine(db);
            var table = engine.MappedReaderTable;
            var tx = db.BeginTransaction();
            tx.GetCollection("docs").Insert(Row(2, new string('x', 20000)));
            var injected = new InvalidOperationException("injected " + fault);
            if (fault == "rollback-write") ((LiteTransaction)tx).Storage.SimulateDiskWriteFail = _ => throw injected;
            else FailAt("handle-after-release", injected);
            var error = Record.Exception(() => db.Dispose());
            EngineState.SimulateProcessCrash = null;
            error.Should().NotBeNull("the failure of the handle's close surfaces");
            (ReferenceEquals(error, injected) || ReferenceEquals(error.InnerException, injected)).Should().BeTrue(error.ToString());
            tx.State.Should().NotBe(LiteTransactionState.Active);
            engine.Disposed.Should().BeTrue("the engine is disposed even though settling the handles threw");
            engine.Parked.Should().BeFalse("a connection whose handles failed to close is never parked");
            Lease(db).Parked.Should().BeFalse();
            table.ParkedConnection.Should().BeNull();
            var requester = Requester();
            var result = requester.Do("direct");
            Report(result);
            result.Ok.Should().BeTrue("the participant was released: " + result.Line);
            Closed(requester);
            using var reopened = new LiteDatabase(Connection(Lingering));
            Engine(reopened).Should().NotBeSameAs(engine, "nothing was parked");
            Docs(reopened).Should().Equal("1=saved");
            db.Dispose();
        }

        // Rule 4 of 6.2, abandoned: the handle's release failed before it unbound its tenure, so the handle left the
        // connection but its pin is still bound to it. Dispose does not park, and does not wait for that tenure.
        [OneFileFact]
        public void Abandoned_handle_tenure_keeps_the_connection_from_parking()
        {
            Seed();
            var db = new LiteDatabase(Connection(Lingering));
            var engine = Engine(db);
            var tx = db.BeginTransaction();
            tx.GetCollection("docs").Insert(Row(2));
            var injected = new InvalidOperationException("injected handle release fault");
            FailAt("handle-before-release", injected);
            ((Action)(() => tx.Commit())).Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(injected);
            EngineState.SimulateProcessCrash = null;
            tx.State.Should().Be(LiteTransactionState.Committed);
            engine.Pin.Should().NotBeNull("precondition: the abandoned handle's tenure is still bound to the pin");
            engine.Pin.IsIdle.Should().BeFalse("precondition: the abandoned handle still holds its tenure");
            var clock = Stopwatch.StartNew();
            db.Dispose();
            clock.Stop();
            engine.Parked.Should().BeFalse("an abandoned handle keeps the connection from parking");
            engine.Disposed.Should().BeTrue();
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "the refusal does not wait for the abandoned tenure to end");
            using var reopened = new LiteDatabase(Connection(Lingering));
            Engine(reopened).Should().NotBeSameAs(engine);
            using (var next = reopened.BeginTransaction())
            {
                next.GetCollection("docs").Insert(Row(3));
                next.Commit();
            }
            Docs(reopened).Should().Equal("1=saved", "2=saved", "3=saved");
        }

        // Section 8: error 141 (a handle begun on the thread whose legacy transaction another connection of the
        // participant owns) lives on the participant. The refusal and the rollback are the same before and after
        // the connection was parked and adopted.
        [OneFileFact]
        public void Foreign_handle_error_141_survives_adoption()
        {
            Seed();
            var first = this.RefuseForeignHandle(null);
            first.Parked.Should().BeTrue("the database parked its connection after the foreign transaction ended");
            var adopted = this.RefuseForeignHandle(first);
            adopted.Should().BeSameAs(first);
        }

        private SharedEngine RefuseForeignHandle(SharedEngine expected)
        {
            SharedEngine engine;
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                engine = Engine(db);
                if (expected != null) engine.Should().BeSameAs(expected, "the reopen adopted the parked connection");
                Docs(db).Should().Equal("1=saved");
                using (var foreign = new LiteDatabase(Connection(Lingering)))
                {
                    Engine(foreign).MappedReaderTable.Should().BeSameAs(engine.MappedReaderTable, "one participant");
                    foreign.BeginTrans().Should().BeTrue();
                    foreign.GetCollection("docs").Insert(Row(8, "foreign"));
                    var refused = ((Action)(() => db.BeginTransaction())).Should().Throw<LiteException>().Which;
                    refused.ErrorCode.Should().Be(LiteException.SAME_THREAD_TRANSACTION);
                    db.TransactionHandles.ActiveCount.Should().Be(0, "the refused begin registered nothing");
                    foreign.Rollback().Should().BeTrue();
                }
                using (var tx = db.BeginTransaction())
                {
                    tx.GetCollection("docs").Insert(Row(9, "handle"));
                    tx.Rollback();
                }
                Docs(db).Should().Equal("1=saved");
            }
            return engine;
        }

        // Design 6.1 for handles: a begin goes through the lease. A lease released by its database never begins a
        // handle on the connection, also once another database adopted that connection.
        [OneFileFact]
        public void Released_lease_never_begins_a_handle_on_the_adopted_connection()
        {
            Seed();
            var db = new LiteDatabase(Connection(Lingering));
            Docs(db).Should().Equal("1=saved");
            var lease = Lease(db);
            db.Dispose();
            lease.Parked.Should().BeTrue();
            using var adopter = new LiteDatabase(Connection(Lingering));
            Engine(adopter).Should().BeSameAs(lease.Engine);
            ((Action)(() => lease.BeginHandle())).Should().Throw<ObjectDisposedException>();
            using var tx = adopter.BeginTransaction();
            tx.GetCollection("docs").Insert(Row(6));
            tx.Commit();
            Docs(adopter).Should().Equal("1=saved", "6=saved");
        }
    }
}
#endif
