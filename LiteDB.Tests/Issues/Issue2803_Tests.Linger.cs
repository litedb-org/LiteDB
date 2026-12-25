#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>A Shared connection that waits for its next database keeps the errors of both apart, and its own two in order.</summary>
    public partial class Issue2803_Tests
    {
        private static ConnectionString Lingering(Database file, int linger = 30000) => new ConnectionString
        {
            Filename = file.Filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = linger
        };

        private static SharedEngine Connection(LiteDatabase database) =>
            (SharedEngine)SharedConnectionLease.Unwrap((ILiteEngine)Field(database, "_engine"));

        /// <summary>A database opened from a connection string reaches the connection through a lease.</summary>
        [OneFileFact]
        public void Failure_in_the_client_of_a_released_lease_stays_out_of_the_adopted_connection()
        {
            using var file = new Database(null);
            file.Seed();
            var text = Lingering(file);
            var fault = new Fault(new IOException("injected rollback failure"));
            Exception RollBack(LiteDatabase db, Func<Exception> call) => Record.Exception(() =>
            {
                using var transaction = db.BeginTransaction();
                transaction.GetCollection("rows").Insert(Row(10, 20000));
                var first = call();
                ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                if (first != null) throw first;
            });
            Exception error = null, failure;
            var released = new LiteDatabase(text);
            released.GetCollection("rows").Count().Should().Be(Rows);
            released.Dispose();

            using (var db = new LiteDatabase(text))
            {
                Connection(db).Should().BeSameAs(Connection(released));
                failure = RollBack(db, () => { Record.Exception(() => released.Execute("SELECT $ FROM rows")).Should().NotBeNull(); return null; });
            }
            failure.Should().BeSameAs(fault.Error);

            using (var db = new LiteDatabase(text))
                failure = RollBack(db, () => error = Record.Exception(() => db.GetCollection<Throws>("rows").Insert(new Throws())));
            error.Should().NotBeNull();
            failure.Should().BeSameAs(error);
            Attached(failure, fault.Error, "LiteDB.TransactionCleanupError");
        }

        /// <summary>A handle and a result of the released database are used beside a handle of the next one.</summary>
        [OneFileFact]
        public void Objects_of_a_released_database_do_not_touch_the_errors_of_the_next_one()
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected rollback failure"));
            var released = new LiteDatabase(Lingering(file));
            var ended = released.BeginTransaction();
            ended.GetCollection("rows").Count().Should().Be(Rows);
            ended.Rollback();
            var buffered = released.Execute("SELECT $ FROM rows");
            released.Dispose();
            Exception first = null;

            using (var db = new LiteDatabase(Lingering(file)))
            {
                Connection(db).Should().BeSameAs(Connection(released));
                Record.Exception(() =>
                {
                    using var transaction = db.BeginTransaction();
                    transaction.GetCollection("rows").Insert(Row(10, 20000));
                    ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                    Record.Exception(() => ended.GetCollection("rows").Count()).Should().NotBeNull();
                }).Should().BeSameAs(fault.Error, "no call of this database failed");
            }

            using (var db = new LiteDatabase(Lingering(file)))
            {
                Record.Exception(() =>
                {
                    using var transaction = db.BeginTransaction();
                    first = RefuseCommit(transaction);
                    ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                    while (buffered.Read()) { }
                    if (first != null) throw first;
                }).Should().BeSameAs(first).And.NotBeNull();
                Attached(first, fault.Error, "LiteDB.TransactionCleanupError");
            }
        }

        /// <summary>The database ends the tenure of its last write, and then its connection: both fail.</summary>
        [OneFileTheory]
        [InlineData(0)]
        [InlineData(30000)]
        public void Close_of_a_database_reports_the_first_of_two_failures(int linger)
        {
            using var file = new Database(null);
            file.Seed();
            var db = new LiteDatabase(Lingering(file, linger));
            var engine = Connection(db);
            engine.PinIdleLimit = engine.PinHoldLimit = TimeSpan.FromMinutes(1);
            db.GetCollection("rows").Insert(Row(10));
            var first = new IOException("injected close failure of the tenure");
            var second = new IOException("injected close failure of the connection");
            Field(engine, "_pin").Should().NotBeNull();
            var closes = 0;
            engine.OwnershipStage = stage =>
            {
                if (stage == "core-closed" && System.Threading.Interlocked.Increment(ref closes) == 1) throw first;
                if (stage == "before-connection-close") throw second;
            };

            var failure = Record.Exception(() => db.Dispose());

            engine.OwnershipStage = null;
            failure.Should().BeSameAs(first);
            Attached(failure, second, ReleaseKey);
        }
    }
}
#endif
