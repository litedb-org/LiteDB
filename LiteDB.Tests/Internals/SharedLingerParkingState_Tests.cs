#if NET8_0_OR_GREATER
using System;
using System.Globalization;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;
using Xunit.Abstractions;
using LiteDB.Tests;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S6, review r-linger-s6: state a connection gathers while it is used must never reach
    /// the database that adopts it. A rebuild that changes the password or collation updates the connection's
    /// settings in place (F1), a lost transaction of the previous database (F2), a call still in flight when its
    /// database is disposed (F3), and the "leaving" word of a writable process (F4).
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerParkingState_Tests : SharedLingerExclusiveFixture
    {
        public SharedLingerParkingState_Tests(ITestOutputHelper output) : base(output) { }

        public override void Dispose()
        {
            SharedConnectionLease.LeaseStage = null;
            base.Dispose();
        }

        private static ConnectionString With(ConnectionString connection, Action<ConnectionString> change)
        {
            change(connection);
            return connection;
        }

        // Whether a cold open (nothing parked, nothing idle) with these settings fails.
        private static Exception ColdOpen(ConnectionString connection)
        {
            LiteDatabase.ReleaseAllIdle();
            try
            {
                using var db = new LiteDatabase(connection);
                db.GetCollection("docs").Count();
                return null;
            }
            catch (Exception error) { return error; }
        }

        // F1 (R1): a rebuild rekeys the file; an opener with the OLD password must meet the password check of a
        // cold open, never adopt the rekeyed connection and read the data.
        [OneFileFact]
        public void Rebuild_to_another_password_never_parks_for_the_old_password()
        {
            using (var seed = new LiteDatabase(Connection(0, password: "first"))) seed.GetCollection("docs").Insert(Row(1));
            SharedEngine rebuilt;
            using (var db = new LiteDatabase(Connection(Lingering, password: "first")))
            {
                db.Rebuild(new RebuildOptions { Password = "second" });
                Docs(db).Should().Equal("1=saved");
                rebuilt = Engine(db);
            }
            rebuilt.Parked.Should().BeFalse("its settings changed in place since its lease's fingerprint was taken");
            rebuilt.Disposed.Should().BeTrue();
            ((Action)(() => new LiteDatabase(Connection(Lingering, password: "first")).GetCollection("docs").Count()))
                .Should().Throw<LiteException>("the file is encrypted with the new password");
            using var db2 = new LiteDatabase(Connection(Lingering, password: "second"));
            Docs(db2).Should().Equal("1=saved");
        }

        // F1, RemovePassword variant: the rebuild decrypts the file; an opener with the old password behaves as a
        // cold open does, and never through the rebuilt connection.
        [OneFileFact]
        public void Rebuild_that_removes_the_password_never_parks_for_the_old_password()
        {
            using (var seed = new LiteDatabase(Connection(0, password: "first"))) seed.GetCollection("docs").Insert(Row(1));
            SharedEngine rebuilt;
            using (var db = new LiteDatabase(Connection(Lingering, password: "first")))
            {
                db.Rebuild(new RebuildOptions { RemovePassword = true });
                rebuilt = Engine(db);
            }
            rebuilt.Parked.Should().BeFalse("its password changed in place");
            rebuilt.Disposed.Should().BeTrue();
            var cold = ColdOpen(Connection(Lingering, password: "first"));
            Exception error = null;
            try
            {
                using var db = new LiteDatabase(Connection(Lingering, password: "first"));
                Engine(db).Should().NotBeSameAs(rebuilt);
                db.GetCollection("docs").Count();
            }
            catch (Exception e) when (!(e is Xunit.Sdk.XunitException)) { error = e; }
            (error == null).Should().Be(cold == null, "an opener behaves as a cold open: " + error?.Message + " / " + cold?.Message);
            using var plain = new LiteDatabase(Connection(Lingering));
            Docs(plain).Should().Equal("1=saved");
        }

        // F1 (R2): the same for the collation, which a rebuild also changes in place.
        [OneFileFact]
        public void Rebuild_to_another_collation_never_parks_for_the_old_collation()
        {
            // Culture-independent: the current culture with two sort options.
            var old = Collation.Default;
            var rebuiltCollation = new Collation(LCID.Current, CompareOptions.None);
            using (var seed = new LiteDatabase(With(Connection(0), c => c.Collation = old))) seed.GetCollection("docs").Insert(Row(1));
            SharedEngine rebuilt;
            using (var db = new LiteDatabase(With(Connection(Lingering), c => c.Collation = old)))
            {
                db.Rebuild(new RebuildOptions { Collation = rebuiltCollation });
                rebuilt = Engine(db);
            }
            rebuilt.Parked.Should().BeFalse("its collation changed in place");
            rebuilt.Disposed.Should().BeTrue();
            var cold = ColdOpen(With(Connection(Lingering), c => c.Collation = old));
            cold.Should().NotBeNull("a cold open with the old collation is refused");
            ((Action)(() => new LiteDatabase(With(Connection(Lingering), c => c.Collation = old)).Dispose()))
                .Should().Throw<LiteException>();
        }

        // F2 (R3): a transaction loss recorded for this thread by the previous database is not the adopter's.
        // Injected: a natural loss needs a stopped core, which leaves the file uncertain and so never parks.
        [OneFileFact]
        public void Lost_transaction_of_the_previous_database_is_not_reported_to_the_adopter()
        {
            Seed();
            SharedEngine parked;
            using (var db = new LiteDatabase(Connection(Lingering))) { Docs(db); parked = Engine(db); }
            parked.Parked.Should().BeTrue();
            var field = typeof(SharedEngine).GetField("_lost", BindingFlags.Instance | BindingFlags.NonPublic);
            var entryType = typeof(SharedEngine).GetNestedType("LostTransaction", BindingFlags.NonPublic);
            var list = Activator.CreateInstance(field.FieldType);
            var entry = Activator.CreateInstance(entryType);
            entryType.GetField("Owner").SetValue(entry, new WeakReference<Thread>(Thread.CurrentThread));
            entryType.GetField("Failure").SetValue(entry, new System.IO.IOException("old database's loss"));
            field.FieldType.GetMethod("Add").Invoke(list, new[] { entry });
            field.SetValue(parked, list);
            using var adopter = new LiteDatabase(Connection(Lingering));
            Engine(adopter).Should().BeSameAs(parked);
#pragma warning disable CS0618
            var error = Record.Exception(() => adopter.Commit());
#pragma warning restore CS0618
            error.Should().BeNull("a fresh database has no transaction and no loss to report");
        }

        // F3 (R4, D12 with parking): a release that finds a call in flight (counted and admitted by the lease,
        // not yet in the connection) never parks, so that call can never run on a connection another database adopted.
        [OneFileFact]
        public void Release_with_a_call_in_flight_never_parks()
        {
            Seed();
            var db = new LiteDatabase(Connection(Lingering));
            var engine = Engine(db);
            var docs = db.GetCollection("docs");
            docs.Count().Should().Be(1);
            using var atCall = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            Thread caller = null;
            SharedConnectionLease.LeaseStage = (stage, _) =>
            {
                if (stage == "call-admitted" && ReferenceEquals(Thread.CurrentThread, caller)) { atCall.Set(); go.Wait(TimeSpan.FromSeconds(20)); }
            };
            try
            {
                Exception callError = null;
                caller = new Thread(() => { try { docs.Count(); } catch (Exception e) { callError = e; } }) { IsBackground = true };
                caller.Start();
                atCall.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                var disposer = new Thread(() => db.Dispose()) { IsBackground = true };
                disposer.Start();
                var disposedWhileHeld = disposer.Join(TimeSpan.FromSeconds(3));
                SharedEngine adopted = null;
                if (disposedWhileHeld && engine.Parked)
                {
                    using var other = new LiteDatabase(Connection(Lingering));
                    adopted = Engine(other);
                    go.Set();
                    caller.Join(TimeSpan.FromSeconds(10));
                }
                go.Set();
                caller.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
                disposer.Join(TimeSpan.FromSeconds(15)).Should().BeTrue();
                DatabaseEngineLease(db).Release.Should().Be(SharedLeaseRelease.InFlight);
                adopted.Should().BeNull("a release with a call in flight disposes for real; nothing is parked for another database");
                engine.Parked.Should().BeFalse();
                engine.Disposed.Should().BeTrue();
            }
            finally { SharedConnectionLease.LeaseStage = null; go.Set(); }
        }

        // F4 (mutant C): a writable process whose last connection parked says it is leaving; adopting that
        // connection makes it a possible writer again, so another writable leaver is no longer the last one.
        [OneFileFact]
        public void Adopting_a_writable_connection_withdraws_the_leaving_word()
        {
            Seed();
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                Docs(db).Should().Equal("1=saved");
                table = Engine(db).MappedReaderTable;
            }
            table.ParkedConnection.Should().NotBeNull();
            long Leaving() => table.Authority.Map.Load(table.Authority.Block + SharedMemoryLayout.Leaving);
            Leaving().Should().Be(1, "the last writable connection published that this process is leaving");
            using var adopter = new LiteDatabase(Connection(Lingering));
            table.ParkedConnection.Should().BeNull("it was adopted");
            Leaving().Should().Be(0, "the adopted writable connection may write");
        }

        private static SharedConnectionLease DatabaseEngineLease(LiteDatabase db) => LiteDB.Tests.DatabaseEngine.Lease(db);
    }
}
#endif
