using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>Which error comes first for the engine and for later calls, and how long an error is remembered.</summary>
    public partial class Issue2803_Tests
    {
        private sealed class OwnedException : Exception
        {
            internal object Owner { get; set; }
        }

        /// <summary>The connection remembers its last error, which can refer to the connection: both can be collected.</summary>
        [Theory]
        [SharedLayouts]
        public void Error_that_refers_to_a_connection_does_not_keep_it_in_memory(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();

            var connection = FailWithOwner(file, oneFile);

            for (var i = 0; i < 50 && connection.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                System.Threading.Thread.Sleep(20);
            }
            connection.IsAlive.Should().BeFalse();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference FailWithOwner(Database file, bool oneFile)
        {
            using var db = new LiteDatabase(new SharedEngine(Sharing(file, oneFile)));
            IEnumerable<BsonDocument> Input()
            {
                yield return Row(50);
                throw new OwnedException { Owner = db };
            }
            Record.Exception(() => db.GetCollection("rows").Insert(Input())).Should().BeOfType<OwnedException>();
            return new WeakReference(db);
        }

        /// <summary>
        /// A statement finds damage, and then the end of its input fails: the damage is what stopped the engine, so later
        /// calls name it, and the file is marked for recovery.
        /// </summary>
        [Theory]
        [InlineData("insert")]
        [InlineData("into")]
        public void Damage_found_by_a_statement_is_what_stopped_the_engine(string statement)
        {
            using var file = new Database(null);
            using (var db = new LiteDatabase(new LiteEngine(file.Settings())))
                db.GetCollection("rows").Insert(Enumerable.Range(1, 500).Select(id => Row(id, 7000)));
            var damage = LiteException.InvalidDatafileState("injected damage");
            var end = new IOException("injected failure of the input's end");
            using (var engine = new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                IEnumerable<BsonDocument> Input()
                {
                    try
                    {
                        engine.SimulateDiskReadFail = _ => throw damage;
                        yield return Row(1);
                    }
                    finally { throw end; }
                }
                engine.RegisterSystemCollection("$source", () => Input());

                var failure = Record.Exception(() =>
                {
                    if (statement == "insert") engine.Insert("rows", Input(), BsonAutoId.Int32);
                    else db.Execute("SELECT $ INTO rows FROM $source");
                });

                engine.SimulateDiskReadFail = null;
                failure.Should().BeSameAs(damage);
                Attached(failure, end, "LiteDB.InputRelease");
                Record.Exception(() => engine.Insert("rows", new[] { Row(1000) }, BsonAutoId.Int32))
                    .ToString().Should().Contain(damage.Message).And.NotContain(end.Message);
            }
            TempFile.ReadAllBytesShared(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(1);
        }

        /// <summary>The transform of the first row fails, which does not stop the engine, and then the release of the query does.</summary>
        [Fact]
        public void Engine_that_a_failed_release_stopped_names_that_and_not_the_transform()
        {
            var first = new IOException("injected failure of the transform");
            var release = new IOException("injected release failure");
            using var engine = new LiteEngine(new EngineSettings
            {
                DataStream = new MemoryStream(), LogStream = new MemoryStream(), ReadTransform = (collection, value) => throw first
            });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            FailRelease(engine, release);

            var failure = Record.Exception(() => engine.Query("rows", new Query()));

            failure.Should().BeSameAs(first);
            Attached(failure, release, QueryKey);
            Record.Exception(() => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32))
                .ToString().Should().Contain(release.Message).And.NotContain(first.Message);
        }

        /// <summary>A document cannot be mapped, and the end of the query finds damage: the engine stops, as after a failed query.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Damage_found_behind_a_document_that_could_not_be_mapped_stops_the_engine(bool handle)
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("aged").Insert(new BsonDocument { ["_id"] = 1, ["Age"] = "bad" });
            var damage = LiteException.InvalidDatafileState("injected damage");
            using var transaction = handle ? db.BeginTransaction() : null;
            var aged = handle ? transaction.GetCollection<Aged>("aged") : db.GetCollection<Aged>("aged");
            var hits = FailRelease(engine, damage);

            var failure = Record.Exception(() => aged.FindAll().ToList());

            hits().Should().BeGreaterThan(0);
            failure.Should().NotBeNull().And.NotBeSameAs(damage);
            if (!handle) Attached(failure, damage, QueryKey);
            Record.Exception(() => db.GetCollection("aged").Count()).Should().NotBeNull("the engine stopped");
        }

        /// <summary>A group that failed is ended where it is, and its end does not hide why.</summary>
        [Fact]
        public void Abandoned_group_is_not_read_to_its_end()
        {
            var read = 0;
            var end = new InvalidOperationException("injected failure of the end");
            IEnumerable<BsonDocument> Source()
            {
                try { while (read < 10) { read++; yield return Row(read); } }
                finally { if (read > 0) throw end; }
            }
            var group = new DocumentCacheEnumerable(Source(), null);
            var source = (IEnumerator<BsonDocument>)Field(group, "_enumerator");
            source.MoveNext().Should().BeTrue();
            var first = new FormatException("the group failed");

            group.Abandon(first);

            read.Should().Be(1);
            Attached(first, end, QueryKey);
        }

        /// <summary>
        /// A call that is refused leaves a transaction handle active, and its error leaves the using block, whose rollback
        /// fails: the first error is thrown. After a success, the failed rollback is news.
        /// </summary>
        [Theory]
        [InlineData("capability", false, null)]
        [InlineData("commit", false, null)]
        [InlineData("commit", true, null)]
        [SharedLayouts("capability", false)]
        [SharedLayouts("commit", false)]
        [SharedLayouts("commit", true)]
        public void Failed_rollback_of_a_disposed_handle_does_not_hide_a_refused_call(string refused, bool wentOn, bool? oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected rollback failure"));
            using (var engine = oneFile == null ? (ILiteEngine)new LiteEngine(file.Settings()) : new SharedEngine(Sharing(file, oneFile.Value)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                Exception first = null;
                var failure = Record.Exception(() =>
                {
                    using var transaction = db.BeginTransaction();
                    var rows = transaction.GetCollection("rows");
                    rows.Insert(Row(10, 20000));
                    first = Record.Exception(() =>
                    {
                        if (refused == "capability") transaction.GetCollection("$dump").Query().ToList();
                        else
                        {
                            using var open = rows.FindAll().GetEnumerator();
                            open.MoveNext();
                            transaction.Commit();
                        }
                    });
                    if (wentOn) rows.Count().Should().Be(Rows + 1);
                    ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                    if (!wentOn && first != null) throw first;
                });

                fault.Hits.Should().Be(1);
                first.Should().NotBeNull();
                if (wentOn) failure.Should().BeSameAs(fault.Error);
                else
                {
                    failure.Should().BeSameAs(first);
                    Attached(failure, fault.Error, "LiteDB.TransactionCleanupError");
                    // The end of a result around it looks there.
                    if (oneFile != null) ((SharedCallFailure)Field(engine, "_callFailure")).Current.Should().BeSameAs(first);
                }
            }
            file.Verify();
        }

        /// <summary>A call on a completed handle is refused, and then the end of a result around it fails.</summary>
        [Theory]
        [SharedLayouts]
        public void Failed_end_of_a_result_does_not_hide_a_refused_call_of_a_handle(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected release failure");
            using var engine = new SharedEngine(Sharing(file, oneFile));
            using var db = new LiteDatabase(engine, disposeOnClose: false);

            var failure = Record.Exception(() =>
            {
                using var reader = engine.Query("large", new Query());
                reader.Read().Should().BeTrue();
                var transaction = db.BeginTransaction();
                var rows = transaction.GetCollection("rows");
                transaction.Commit();
                FailEnd(reader, release);
                rows.Insert(Row(30));
            });

            failure.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("completed");
            Attached(failure, release, ReleaseKey);
        }

        /// <summary>Nothing failed before, but two steps of the end do: the first one is thrown.</summary>
        [Theory]
        [SharedLayouts]
        public void End_of_a_result_throws_the_first_of_two_errors(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var first = new IOException("injected failure of the query's end");
            var release = new IOException("injected release failure");
            using var engine = new SharedEngine(Sharing(file, oneFile));
            var reader = engine.Query("large", new Query());
            reader.Read().Should().BeTrue();
            var cleanup = Field(reader, "_cleanup");
            var query = cleanup.GetType().GetField("_reader", BindingFlags.Instance | BindingFlags.NonPublic);
            ((IDisposable)query.GetValue(cleanup)).Dispose();
            query.SetValue(cleanup, new FailingReader(first));
            FailEnd(reader, release);

            var failure = Record.Exception(() => reader.Dispose());

            failure.Should().BeSameAs(first);
            Attached(failure, release, ReleaseKey);
        }

        /// <summary>The same for a result that has no resources of its own, and for one that failed without a connection.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Plain_shared_reader_reports_its_first_error(bool read)
        {
            var first = new IOException("injected failure of the query's end");
            var bad = new FormatException("the row failed");
            var release = new IOException("injected release failure");
            var reader = new SharedDataReader(read ? new BufferedDataReader(new BsonValue[0], "rows",
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(bad)) : (IBsonDataReader)new FailingReader(first), () => throw release);
            if (read) Record.Exception(() => reader.Read()).Should().BeSameAs(bad);

            var failure = Record.Exception(() => reader.Dispose());

            failure.Should().BeSameAs(read ? null : first);
            Attached(read ? bad : first, release, ReleaseKey);
        }

        /// <summary>Reading fails on one thread and the result ends on another: attached, unless the reading went on.</summary>
        [Theory]
        [SharedLayouts(false)]
        [SharedLayouts(true)]
        public void Failed_end_on_another_thread_is_attached_to_the_failed_read(bool readOn, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var first = new FormatException("the transform failed");
            var release = new IOException("injected release failure");
            var settings = Sharing(file, oneFile);
            settings.ReadTransform = (collection, value) => collection == "large" && value["_id"] == 200 ? throw first : value;
            using var engine = new SharedEngine(settings);
            var reader = engine.Query("large", new Query());
            Record.Exception(() => { while (reader.Read()) { } }).Should().BeSameAs(first);
            if (readOn) reader.Read().Should().BeTrue();
            FailEnd(reader, release);
            Exception ended = null;

            OnAnotherThread(() => ended = Record.Exception(() => reader.Dispose()));

            ended.Should().BeSameAs(readOn ? release : null);
            if (!readOn) Attached(first, release, ReleaseKey);
        }

        /// <summary>The query behind a small result could not be ended, and a later call fails before the bad row is reached.</summary>
        [Fact]
        public void Failed_end_of_a_buffered_query_does_not_hide_the_error_of_a_later_call()
        {
            using var file = new Database(null);
            file.Seed();
            var release = new IOException("injected release failure");
            using var engine = new SharedEngine(Sharing(file, false));
            var releases = 0;
            engine.OwnershipStage = stage => { if (stage == "ended-transaction-thread" && releases++ == 0) throw release; };

            var failure = Record.Exception(() =>
            {
                using var reader = engine.Query("rows", BadRow());
                engine.OwnershipStage = null;
                reader.Read().Should().BeTrue();
                engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            });

            failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            Attached(failure, release, ReleaseKey);
        }

        /// <summary>A small result ended with a bad row, and then no lease can be had: the rows and their error are the result.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Failed_lease_probe_does_not_hide_a_bad_row(bool beside)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            using var engine = new SharedEngine(Sharing(file, false));
            using var other = beside ? engine.Query("large", new Query { ForUpdate = true }) : null;
            var field = typeof(SharedEngine).GetField("_readers", BindingFlags.Instance | BindingFlags.NonPublic);
            var registry = (ISharedReaderRegistry)field.GetValue(engine);
            var full = new FullRegistry(registry);
            field.SetValue(engine, full);
            Exception failure;
            try
            {
                using var reader = engine.Query("rows", BadRow());
                reader.Read().Should().BeTrue();
                reader.Read().Should().BeTrue();
                failure = Record.Exception(() => reader.Read());
            }
            finally { field.SetValue(engine, registry); }

            failure.Should().NotBeNull().And.NotBeSameAs(full.Error);
            Attached(failure, full.Error, ReleaseKey);
        }

        private sealed class FullRegistry : ISharedReaderRegistry
        {
            private readonly ISharedReaderRegistry _registry;
            internal FullRegistry(ISharedReaderRegistry registry) => _registry = registry;
            internal Exception Error { get; } = new SharedGenerationCapacityException();
            public IDisposable Register(int version) => _registry.Register(version);
            public IDisposable RegisterUnscanned(int version) => _registry.RegisterUnscanned(version);
            public void Probe(int version) => throw this.Error;
            public int? OldestVersion() => _registry.OldestVersion();
            public int[] LiveVersions() => _registry.LiveVersions();
            public void Dispose() => _registry.Dispose();
        }

#if NET8_0_OR_GREATER
        /// <summary>A small result of the cached snapshot ended with a bad row, and then the lease cannot be given back.</summary>
        [MappedFact]
        public void Failed_end_of_a_cached_snapshot_is_attached_to_the_bad_row()
        {
            using var file = new MappedTestFile();
            var release = new IOException("injected lease failure");
            var settings = new EngineSettings { SharedOneFile = false, Filename = file };
            using var engine = new SharedEngine(settings) { CoordinatedIdleLimit = TimeSpan.FromMinutes(1) };
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("rows").Insert(Enumerable.Range(1, Rows).Select(id => Row(id)));
            for (var i = 0; i < 3; i++) db.GetCollection("rows").FindById(1);
            var snapshot = Property(engine, "_cachedSnapshot").GetValue(engine);
            // Retired, the last reader closes it.
            snapshot.GetType().GetProperty("Retired", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(snapshot, true);
            snapshot.GetType().GetField("Retired", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(snapshot, true);
            var lease = Property(snapshot, "Lease");
            ((IDisposable)lease.GetValue(snapshot))?.Dispose();
            lease.SetValue(snapshot, new FailingReader(release));

            using var reader = engine.Query("rows", BadRow());
            reader.Read().Should().BeTrue();
            reader.Read().Should().BeTrue();
            var failure = Record.Exception(() => reader.Read());

            failure.Should().NotBeNull().And.NotBeSameAs(release);
            Attached(failure, release, ReleaseKey);
        }
#endif
    }
}
