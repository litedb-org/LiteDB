#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S6 (design v2.3 sections 5.1, 6.2, 6.3): the last Dispose parks its connection in
    /// the idle participant; a later open with equal settings adopts that very connection, anything else
    /// disposes it before the participant closes.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerParking_Tests : SharedLingerExclusiveFixture
    {
        public SharedLingerParking_Tests(ITestOutputHelper output) : base(output) { }

        public override void Dispose()
        {
            SharedMemoryReaderTable.ParkingStage = null;
            base.Dispose();
        }

        // Opens, uses and disposes one database; returns its connection and participant.
        private (SharedEngine Engine, SharedMemoryReaderTable Table) Use(ConnectionString connection, Action<LiteDatabase> work)
        {
            using var db = new LiteDatabase(connection);
            work(db);
            return (Engine(db), Engine(db).MappedReaderTable);
        }

        private static ConnectionString With(ConnectionString connection, Action<ConnectionString> change)
        {
            change(connection);
            return connection;
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Reopen_with_equal_settings_adopts_the_parked_connection(bool readOnly)
        {
            Seed();
            var connection = Connection(Lingering, readOnly: readOnly);
            var (first, table) = Use(connection, db => Docs(db).Should().Equal("1=saved"));
            table.Idle.Should().BeTrue();
            table.ParkedConnection.Should().BeSameAs(first, "the last Dispose parked its connection");
            first.Parked.Should().BeTrue();
            first.Disposed.Should().BeFalse("a parked connection is not disposed");
            using (var db = new LiteDatabase(connection))
            {
                Engine(db).Should().BeSameAs(first, "an opener with equal settings adopts the parked connection");
                Engine(db).Parked.Should().BeFalse();
                table.Idle.Should().BeFalse();
                table.ParkedConnection.Should().BeNull();
                Docs(db).Should().Equal("1=saved");
                if (!readOnly) db.GetCollection("docs").Insert(Row(2));
            }
            table.ParkedConnection.Should().BeSameAs(first, "the adopting database's Dispose parked it again");
            LogEmpty.Should().BeTrue("the idle checkpoint ran before parking");
            LiteDatabase.ReleaseIdle(Filename);
            first.Disposed.Should().BeTrue("releasing the idle participant disposes its parked connection");
            table.Closed.Should().BeTrue();
            DocsNow().Should().Equal(readOnly ? new[] { "1=saved" } : new[] { "1=saved", "2=saved" });
        }

        // I10: linger off builds nothing of parking: every open constructs a connection, every Dispose closes it.
        [OneFileFact]
        public void Linger_off_never_parks()
        {
            Seed();
            var (first, table) = Use(Connection(0), db => Docs(db).Should().Equal("1=saved"));
            first.Disposed.Should().BeTrue();
            first.Parked.Should().BeFalse();
            table.Closed.Should().BeTrue();
            using var db = new LiteDatabase(Connection(0));
            Engine(db).Should().NotBeSameAs(first);
        }

        // A read-only connection reads through its own core under main, without the participant facade:
        // only the parked flag refuses it.
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Parked_connection_refuses_every_call_until_adopted(bool readOnly)
        {
            Seed();
            var (parked, _) = Use(Connection(Lingering, readOnly: readOnly), db => Docs(db).Should().Equal("1=saved"));
            parked.Parked.Should().BeTrue();
            ((Action)(() => parked.Pragma(Pragmas.USER_VERSION))).Should().Throw<ObjectDisposedException>();
            ((Action)(() => parked.Query("docs", new Query()).Read())).Should().Throw<ObjectDisposedException>();
            ((Action)(() => parked.Insert("docs", new[] { Row(9) }, BsonAutoId.Int32))).Should().Throw<ObjectDisposedException>();
            using var db = new LiteDatabase(Connection(Lingering, readOnly: readOnly));
            Engine(db).Should().BeSameAs(parked);
            db.Pragma(Pragmas.USER_VERSION).AsInt32.Should().Be(0);
            if (!readOnly) db.GetCollection("docs").Insert(Row(9));
            Docs(db).Should().Equal(readOnly ? new[] { "1=saved" } : new[] { "1=saved", "9=saved" });
        }

        // I6: the released lease never reaches the connection again, also once another database adopted it.
        [OneFileFact]
        public void Captured_collection_of_a_disposed_database_never_reaches_the_adopting_one()
        {
            Seed();
            ILiteCollection<BsonDocument> captured;
            SharedEngine first;
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                captured = db.GetCollection("docs");
                captured.Count().Should().Be(1);
                first = Engine(db);
            }
            using var adopting = new LiteDatabase(Connection(Lingering));
            Engine(adopting).Should().BeSameAs(first);
            // Refused by the released lease (or the database above it), never served by the adopted connection.
            ((Action)(() => captured.Insert(Row(5)))).Should().Throw<Exception>().Which.Message.Should().Contain("disposed");
            ((Action)(() => captured.Count())).Should().Throw<Exception>().Which.Message.Should().Contain("disposed");
            Docs(adopting).Should().Equal("1=saved");
        }

        [OneFileFact]
        public void A_second_release_never_disposes_the_parked_connection()
        {
            Seed();
            var db = new LiteDatabase(Connection(Lingering));
            Docs(db).Should().Equal("1=saved");
            var engine = Engine(db);
            var lease = DatabaseEngine.Lease(db);
            db.Dispose();
            lease.Parked.Should().BeTrue();
            lease.Dispose();
            db.Dispose();
            engine.Disposed.Should().BeFalse("a later release of a lease that parked returns without touching the connection");
            Engine(db).MappedReaderTable.Should().BeNull("the parked connection's facade is detached");
            using var reopened = new LiteDatabase(Connection(Lingering));
            Engine(reopened).Should().BeSameAs(engine);
            Docs(reopened).Should().Equal("1=saved");
        }

        // 6.2 rule 5: an open result keeps the connection from parking; rule 4: so does an explicit transaction.
        [OneFileFact]
        public void Open_result_or_explicit_transaction_at_dispose_is_not_parked()
        {
            Seed();
            // A result beyond the buffer budget streams: it stays open after Query returned.
            using (var seed = new LiteDatabase(Connection(0)))
                seed.GetCollection("docs").InsertBulk(Enumerable.Range(10, 400).Select(id => Row(id, new string('r', 400))));
            SharedEngine engine;
            SharedMemoryReaderTable table;
            IBsonDataReader reader;
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                engine = Engine(db);
                table = engine.MappedReaderTable;
                reader = DatabaseEngine.Of(db).Query("docs", new Query());
                reader.Read().Should().BeTrue();
            }
            reader.Dispose();
            engine.Parked.Should().BeFalse();
            engine.Disposed.Should().BeTrue();
            table.ParkedConnection.Should().BeNull();

            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                engine = Engine(db);
                db.BeginTrans().Should().BeTrue();
                db.GetCollection("docs").Insert(Row(3));
            }
            engine.Parked.Should().BeFalse();
            engine.Disposed.Should().BeTrue();
            DocsNow().Should().HaveCount(401).And.NotContain("3=saved");
        }

        // A caller delegate (ReadTransform) means no fingerprint: the connection is never parked.
        [OneFileFact]
        public void Connection_with_a_caller_delegate_is_never_parked()
        {
            Seed();
            var lease = (SharedConnectionLease)Connection(Lingering).CreateEngine(settings => settings.ReadTransform = (_, value) => value);
            var engine = lease.Engine;
            using (var reader = lease.Query("docs", new Query())) reader.Read().Should().BeTrue();
            lease.Dispose();
            lease.Parked.Should().BeFalse();
            engine.Disposed.Should().BeTrue();
        }

        // P1: one engine object per live lease. Two openers race for one parked connection: one adopts it,
        // the other constructs its own.
        [OneFileFact]
        public void Two_openers_never_share_the_parked_connection()
        {
            Seed();
            var (parked, _) = Use(Connection(Lingering), db => Docs(db).Should().Equal("1=saved"));
            using var start = new Barrier(2);
            var opened = new LiteDatabase[2];
            Parallel.For(0, 2, i =>
            {
                start.SignalAndWait();
                opened[i] = new LiteDatabase(Connection(Lingering));
            });
            try
            {
                var engines = opened.Select(Engine).ToArray();
                engines.Should().OnlyHaveUniqueItems();
                engines.Count(engine => ReferenceEquals(engine, parked)).Should().Be(1);
                foreach (var db in opened) Docs(db).Should().Equal("1=saved");
            }
            finally { foreach (var db in opened) db?.Dispose(); }
        }

        // P1, forced: an opener arrives while the last Dispose has stamped but not yet parked. Either the
        // opener attaches first and the Dispose closes its connection for real, never parking it under a
        // live database; the participant stays in use.
        [OneFileFact]
        public void Opener_between_stamp_and_park_keeps_the_disposing_connection_from_parking()
        {
            Seed();
            var db = new LiteDatabase(Connection(Lingering));
            Docs(db).Should().Equal("1=saved");
            var disposing = Engine(db);
            var table = disposing.MappedReaderTable;
            LiteDatabase other = null;
            SharedMemoryReaderTable.ParkingStage = stage =>
            {
                if (stage != "stamped" || other != null) return;
                // Another thread opens now: no connection is parked yet, so it attaches to the active participant.
                var open = Task.Run(() => new LiteDatabase(Connection(Lingering)));
                other = open.GetAwaiter().GetResult();
            };
            db.Dispose();
            SharedMemoryReaderTable.ParkingStage = null;
            using (other)
            {
                other.Should().NotBeNull();
                Engine(other).Should().NotBeSameAs(disposing);
                disposing.Parked.Should().BeFalse("the participant was in use when the park was decided");
                disposing.Disposed.Should().BeTrue();
                table.Idle.Should().BeFalse();
                table.ParkedConnection.Should().BeNull();
                Docs(other).Should().Equal("1=saved");
            }
            table.ParkedConnection.Should().BeSameAs(Engine(other), "the opener's own Dispose parks its connection");
        }

        // P4 (D6): an opener with other settings reuses the idle participant and disposes the parked
        // connection; the participant's final close runs once, after both connections are gone.
        [OneFileFact]
        public void Opener_with_other_settings_evicts_the_parked_connection_and_one_final_close_follows()
        {
            Seed();
            var closes = 0;
            SharedMemoryFinalClose.FinalCloseStage = stage => { if (stage == "admission-release") Interlocked.Increment(ref closes); };
            var (parked, table) = Use(Connection(Lingering), db => Docs(db).Should().Equal("1=saved"));
            table.ParkedConnection.Should().BeSameAs(parked);
            // Process capacity is a fingerprint field the participant does not require to match (capacity
            // requests do not participate in compatibility): the opener reuses the participant.
            var other = With(Connection(Lingering), connection => connection.SharedProcessCapacity = 64);
            SharedEngine second;
            using (var db = new LiteDatabase(other))
            {
                second = Engine(db);
                second.Should().NotBeSameAs(parked);
                second.MappedReaderTable.Should().BeSameAs(table, "the idle participant was reused");
                parked.Disposed.Should().BeTrue("the opener did not adopt it, so it was disposed");
                Volatile.Read(ref closes).Should().Be(0, "the reused participant did not close");
                db.GetCollection("docs").Insert(Row(4));
            }
            Volatile.Read(ref closes).Should().Be(0, "the second connection parked in turn");
            table.ParkedConnection.Should().BeSameAs(second);
            LiteDatabase.ReleaseIdle(Filename);
            Volatile.Read(ref closes).Should().Be(1, "exactly one final close, after both connections are gone");
            second.Disposed.Should().BeTrue();
            table.Closed.Should().BeTrue();
            DocsNow().Should().Equal("1=saved", "4=saved");
        }

        // T3/T4: the expiry takes the parked connection out of its slot and disposes it before the final close.
        [OneFileFact]
        public void Expiry_disposes_the_parked_connection_before_the_final_close()
        {
            Seed();
            SharedEngine parked = null;
            bool? disposedAtClose = null;
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage == "begin" && parked != null && disposedAtClose == null) disposedAtClose = parked.Disposed;
            };
            var (engine, table) = Use(Connection(300), db => db.GetCollection("docs").Insert(Row(2)));
            table.ParkedConnection.Should().BeSameAs(engine);
            parked = engine;
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(20)).Should().BeTrue();
            engine.Disposed.Should().BeTrue();
            disposedAtClose.Should().BeTrue("the drain disposed the parked connection before its final close began");
            DocsNow().Should().Equal("1=saved", "2=saved");
        }

        // X9, sibling half (S4 deferred it to S6): Rebuild in this process next to a parked connection, by
        // the database that adopted it and by one with other settings that evicted it.
        [OneFileTheory]
        [InlineData(true)]
        [InlineData(false)]
        public void Rebuild_next_to_a_parked_sibling_keeps_every_indexed_document(bool adopt)
        {
            Seed(index: 20);
            var (parked, table) = Use(Connection(Lingering), db => Docs(db).Should().Contain("1=saved"));
            table.ParkedConnection.Should().BeSameAs(parked);
            var connection = adopt ? Connection(Lingering) : With(Connection(Lingering), c => c.SharedProcessCapacity = 64);
            using (var db = new LiteDatabase(connection))
            {
                (Engine(db) == parked).Should().Be(adopt);
                if (!adopt) parked.Disposed.Should().BeTrue();
                db.Rebuild().Should().BeGreaterThanOrEqualTo(0);
                var docs = db.GetCollection("docs");
                db.GetCollection("$indexes").Find(Query.EQ("collection", "docs")).Select(index => index["name"].AsString)
                    .Should().Contain("value");
                docs.Count(Query.EQ("value", "saved")).Should().Be(1);
                for (var i = 0; i < 20; i++)
                    docs.FindOne(Query.EQ("value", "indexed-" + i + new string('p', 500)))["_id"].AsInt32.Should().Be(100 + i);
            }
            LiteDatabase.ReleaseIdle(Filename);
            DocsNow().Should().HaveCount(21);
        }

        // Design 7.5: an exclusive open in this process first releases the idle participant, and with it the parked connection.
        [OneFileFact]
        public void Local_direct_open_disposes_the_parked_connection()
        {
            Seed();
            var (parked, table) = Use(Connection(Lingering), db => db.GetCollection("docs").Insert(Row(2)));
            table.ParkedConnection.Should().BeSameAs(parked);
            using (var direct = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct }))
                Docs(direct).Should().Equal("1=saved", "2=saved");
            parked.Disposed.Should().BeTrue();
            table.Closed.Should().BeTrue();
        }

        // S4's exclusive handoff: a parked connection releases when another process asks.
        [OneFileFact]
        public void Direct_open_elsewhere_disposes_the_parked_connection()
        {
            Seed();
            var (parked, table) = Use(Connection(Lingering), db => Docs(db).Should().Equal("1=saved"));
            table.ParkedConnection.Should().BeSameAs(parked);
            var result = Requester().Do("direct");
            Report(result);
            result.Ok.Should().BeTrue(result.Line);
            result.Outcome.Should().Be("acquired");
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            parked.Disposed.Should().BeTrue();
        }

        // Validation (4.2) before adoption: the files at the path are no longer the stamped ones.
        [OneFileFact]
        public void Overwritten_file_is_never_served_by_the_parked_connection()
        {
            Seed();
            var other = Path.Combine(_directory, "other.db");
            using (var db = new LiteDatabase(new ConnectionString { Filename = other }))
                db.GetCollection("docs").Insert(Row(7, "other"));
            var (parked, table) = Use(Connection(Lingering), db => Docs(db).Should().Equal("1=saved"));
            table.ParkedConnection.Should().BeSameAs(parked);
            // In place, as a restore would: the parked connection's admission keeps the file open.
            var bytes = File.ReadAllBytes(other);
            using (var stream = new FileStream(Filename, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.SetLength(0);
                stream.Write(bytes, 0, bytes.Length);
            }
            using var reopened = new LiteDatabase(Connection(Lingering));
            Engine(reopened).Should().NotBeSameAs(parked);
            parked.Disposed.Should().BeTrue();
            Docs(reopened).Should().Equal("7=other");
        }

        // The settings matrix: an opener whose settings differ in any way does not adopt the parked connection.
        public static IEnumerable<object[]> Changes => new (string Name, Action<ConnectionString> Change)[]
        {
            ("read-only", c => c.ReadOnly = true),
            // The file's own collation spelled out (an explicit value differs from none): a cold open accepts it on any culture.
            ("collation", c => c.Collation = Collation.Default),
            ("cache size", c => c.CacheSize = 4L * 1024 * 1024),
            ("initial size", c => c.InitialSize = 64 * 1024),
            ("durable commits", c => c.DurableCommits = false),
            ("memory profile", c => c.MemoryProfile = MemoryProfile.LowMemory),
            ("compact storage", c => c.CompactStorage = CompactStorageMode.Legacy),
            ("auto rebuild", c => c.AutoRebuild = true),
            ("reject invalid local time", c => c.RejectInvalidLocalTime = true),
            ("transaction pages", c => c.TransactionPageLimit = 777),
            ("upgrade", c => c.Upgrade = true),
            ("index migration limit size", c => c.IndexMigrationLimitSize = 1L << 30),
            ("shared memory size", c => c.SharedMemorySize = 2L * 1024 * 1024),
            ("shared process capacity", c => c.SharedProcessCapacity = 64),
            ("shared generation capacity", c => c.SharedGenerationCapacity = 64),
            ("shared linger", c => c.SharedLinger = Lingering - 1),
        }.Select(change => new object[] { change.Name, change.Change });

        [OneFileTheory]
        [MemberData(nameof(Changes))]
        public void Opener_with_any_other_setting_does_not_adopt(string name, Action<ConnectionString> change)
        {
            Seed();
            var (parked, _) = Use(Connection(Lingering), db => Docs(db).Should().Equal("1=saved"));
            parked.Parked.Should().BeTrue();
            using (var db = new LiteDatabase(With(Connection(Lingering), change)))
            {
                Engine(db).Should().NotBeSameAs(parked, name + " differs");
                parked.Disposed.Should().BeTrue(name + ": the parked connection was not adopted, so it was disposed");
                Docs(db).Should().Equal("1=saved");
            }
            LiteDatabase.ReleaseAllIdle();
            // Control: equal settings adopt.
            var (again, _) = Use(Connection(Lingering), db => Docs(db).Should().Equal("1=saved"));
            using (var db = new LiteDatabase(Connection(Lingering))) Engine(db).Should().BeSameAs(again);
        }

        // Password: never adopted with another one; the opener meets the password check of a cold open.
        [OneFileFact]
        public void Opener_with_another_password_never_adopts_the_parked_connection()
        {
            using (var seed = new LiteDatabase(Connection(0, password: "first"))) seed.GetCollection("docs").Insert(Row(1));
            var (parked, _) = Use(Connection(Lingering, password: "first"), db => Docs(db).Should().Equal("1=saved"));
            parked.Parked.Should().BeTrue();
            ((Action)(() => new LiteDatabase(Connection(Lingering, password: "second")).Dispose())).Should().Throw<LiteException>();
            parked.Disposed.Should().BeTrue();
            ((Action)(() => new LiteDatabase(Connection(Lingering)).Dispose())).Should().Throw<Exception>("no password on an encrypted file");
            using var db = new LiteDatabase(Connection(Lingering, password: "first"));
            Docs(db).Should().Equal("1=saved");
        }

        // 6.3: per-connection diagnostics start afresh at adoption ($database reports the recovery a connection saw).
        [OneFileFact]
        public void Adoption_clears_the_previous_databases_recovery_report()
        {
            Seed();
            var (parked, _) = Use(Connection(Lingering), db => Docs(db).Should().Equal("1=saved"));
            var field = typeof(SharedEngine).GetField("_recoveryReport", BindingFlags.Instance | BindingFlags.NonPublic);
            var report = Activator.CreateInstance(field.FieldType, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { 123L, true }, null);
            field.SetValue(parked, report);
            using var db = new LiteDatabase(Connection(Lingering));
            Engine(db).Should().BeSameAs(parked);
            field.GetValue(parked).Should().BeNull();
            db.GetCollection("$database").FindAll().Single()["recoveryDiscardedWalBytes"].AsInt64.Should().Be(0);
        }
    }
}
#endif
