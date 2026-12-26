using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>The first error comes from the code around a query, which the query does not see, and its end fails.</summary>
    public partial class Issue2803_Tests
    {
        private const string QueryKey = "LiteDB.QueryRelease";

        public class Mapped
        {
            public int Id { get; set; }

            public Guid Payload { get; set; }
        }

        /// <summary>The next release of a query's transaction fails.</summary>
        private static Func<int> FailRelease(LiteEngine engine, Exception release)
        {
            var hits = 0;
            engine.GetMonitor().AfterTransactionExit = () =>
            {
                if (hits++ == 0) throw release;
            };
            return () => hits;
        }

        [Theory]
        [InlineData("map")]
        [InlineData("convert")]
        [InlineData("vector")]
        public void Failed_release_does_not_hide_why_a_document_could_not_be_mapped(string read)
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var row = Row(1);
            row["vector"] = new BsonArray(new BsonValue[] { 1.0, 0.0 });
            db.GetCollection("rows").Insert(row);
            var rows = db.GetCollection<Mapped>("rows");
            var release = new InvalidOperationException("injected release failure");
            var hits = FailRelease(engine, release);

            var failure = Record.Exception(() =>
            {
                if (read == "map") rows.FindAll().ToList();
                else if (read == "convert") rows.Query().Select(x => x.Payload).ToList();
                else rows.Query().TopKNearWithScore("$.vector", new[] { 1f, 0f }, 1).ToList();
            });

            hits().Should().BeGreaterThan(0);
            failure.Should().NotBeNull().And.NotBeSameAs(release);
            Attached(failure, release, QueryKey);
        }

        /// <summary>The file of an export cannot be opened, and then the query that it writes cannot end.</summary>
        [Theory]
        [InlineData("json")]
        [InlineData("csv")]
        public void Failed_release_does_not_hide_why_an_export_failed(string format)
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("rows").Insert(new[] { Row(1), Row(2) });
            var release = new InvalidOperationException("injected release failure");
            var hits = FailRelease(engine, release);
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("n"), "rows").Replace('\\', '/');

            var failure = Record.Exception(() => db.Execute("SELECT $ INTO $file({ format: '" + format + "', filename: '" + path + "' }) FROM rows"));

            hits().Should().BeGreaterThan(0);
            failure.Should().BeOfType<DirectoryNotFoundException>();
            Attached(failure, release, QueryKey);
        }

        /// <summary>The documents of a statement can be a query of the caller, which ends when the statement fails.</summary>
        [Theory]
        [InlineData("insert")]
        [InlineData("update")]
        [InlineData("upsert")]
        [InlineData("delete")]
        public void Failed_end_of_the_input_does_not_hide_why_the_statement_failed(string statement)
        {
            using var file = new Database(null);
            file.Seed();
            var release = new InvalidOperationException("injected failure of the source");
            using (var engine = new LiteEngine(file.Settings()))
            {
                IEnumerable<T> Input<T>(T item)
                {
                    try { yield return item; }
                    finally { throw release; }
                }

                var failure = Record.Exception(() =>
                {
                    if (statement == "insert") engine.Insert("rows", Input(Row(1)), BsonAutoId.Int32);
                    else if (statement == "update") engine.Update("rows", Input(Unique(1, 2)));
                    else if (statement == "upsert") engine.Upsert("rows", Input(Unique(1, 2)), BsonAutoId.Int32);
                    else engine.Delete("rows", Input<BsonValue>(null));
                });

                failure.Should().NotBeNull().And.NotBeSameAs(release);
                Attached(failure, release, "LiteDB.InputRelease");
                Record.Exception(() => engine.Insert("rows", Input(Row(9)), BsonAutoId.Int32))
                    .Should().BeSameAs(release, "it is the first error here");
            }
            file.Verify();
        }

        /// <summary>The documents are made from a query of the caller, and making one fails: also then that is the first error.</summary>
        [Theory]
        [InlineData("insert")]
        [InlineData("upsert")]
        [InlineData("update")]
        public void Failed_end_of_the_input_does_not_hide_why_a_document_could_not_be_made(string statement)
        {
            var first = new FormatException("the conversion failed");
            var release = new InvalidOperationException("injected failure of the source");
            // A mapper of its own: the default one is shared with every other test.
            var mapper = new BsonMapper();
            mapper.RegisterType<Guid>(value => throw first, value => Guid.Empty);
            using var db = new LiteDatabase(new MemoryStream(), mapper);
            db.GetCollection("mapped").Insert(new BsonDocument { ["_id"] = 1 });
            var mapped = db.GetCollection<Mapped>("mapped");
            IEnumerable<Mapped> Input()
            {
                try { yield return new Mapped { Id = 1 }; }
                finally { throw release; }
            }

            var failure = Record.Exception(() =>
            {
                if (statement == "insert") mapped.Insert(Input());
                else if (statement == "upsert") mapped.Upsert(Input());
                else mapped.Update(Input());
            });

            failure.Should().BeOfType<LiteException>("the mapper names the member").Which.InnerException.Should().BeSameAs(first);
            Attached(failure, release, "LiteDB.InputRelease");
        }

        /// <summary>The database is closed while a result is open: reading on says so.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Failed_end_of_a_result_does_not_hide_that_the_database_is_closed(bool stopped)
        {
            var release = new InvalidOperationException("injected failure of the source");
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            IEnumerable<BsonDocument> Source()
            {
                try { for (var id = 1; ; id++) yield return Row(id); }
                finally { throw release; }
            }
            engine.RegisterSystemCollection("$endless", () => Source());

            var failure = Record.Exception(() =>
            {
                using var reader = engine.Query("$endless", new Query());
                reader.Read().Should().BeTrue();
                if (stopped) ((EngineState)Field(engine, "_state")).Stop(new IOException("injected failure"));
                else engine.Dispose();
                reader.Read().Should().BeTrue("the first document is already there");
                reader.Read();
            });

            if (stopped) failure.Should().BeOfType<IOException>().Which.Message.Should().Contain("injected failure");
            else failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            Attached(failure, release, QueryKey);
        }

        /// <summary>The caller goes on after a bad row, also the last one: a failed end is news then.</summary>
        [Theory]
        [InlineData(3)]
        [InlineData(Rows)]
        public void Dispose_of_a_direct_result_that_was_read_on_reports_its_own_failure(int bad)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new FormatException("the transform failed");
            var release = new InvalidOperationException("injected failure of the source");
            var settings = file.Settings();
            settings.ReadTransform = (collection, value) => collection == "$rows" && value["_id"] == bad ? throw first : value;
            using var engine = new LiteEngine(settings);
            var ended = 0;
            // The end of an exhausted source runs within Read, so this one fails when the reader gives back the others.
            engine.RegisterSystemCollection("$rows", () => Enumerable.Range(1, Rows).Select(id => Row(id)));
            var failures = 0;
            var reader = engine.Query("$rows", new Query());
            while (true)
            {
                try { if (!reader.Read()) break; }
                catch (FormatException) { failures++; }
            }
            var source = reader.GetType().GetField("_source", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            ((IDisposable)source.GetValue(reader)).Dispose();
            source.SetValue(reader, new FailingEnd(() => { ended++; throw release; }));

            Record.Exception(() => reader.Dispose()).Should().BeSameAs(release);

            failures.Should().Be(1);
            ended.Should().Be(1);
            first.Data.Count.Should().Be(0);
        }

        private sealed class FailingEnd : IEnumerator<BsonDocument>
        {
            private readonly Action _end;
            internal FailingEnd(Action end) => _end = end;
            public BsonDocument Current => null;
            object System.Collections.IEnumerator.Current => null;
            public bool MoveNext() => false;
            public void Reset() { }
            public void Dispose() => _end();
        }

        /// <summary>The end of a failed query finds a damaged file or a failed disk: the engine stops, as without the first error.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Failed_release_of_a_failed_query_still_stops_the_engine(bool damage)
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            var first = new FormatException("the source failed");
            var release = damage ? new LiteException(LiteException.INVALID_DATAFILE_STATE, "injected damage") : (Exception)new IOException("injected failure");
            IEnumerable<BsonDocument> Source()
            {
                yield return Row(1);
                throw first;
            }
            engine.RegisterSystemCollection("$failing", () => Source());
            FailRelease(engine, release);

            var failure = Record.Exception(() =>
            {
                using var reader = engine.Query("$failing", new Query());
                while (reader.Read()) { }
            });

            failure.Should().BeSameAs(first);
            Attached(failure, release, QueryKey);
            Record.Exception(() => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32)).ToString().Should().Contain(release.Message);
        }

        private sealed class FailingSignals : ICoordinationSignals
        {
            internal Exception Release, Begin;
            public void StructuralBegin() { if (Begin != null) throw Begin; }
            public int Ended;
            public void StructuralEnd(int readVersion) { Ended++; if (Release != null) throw Release; }
            public void SlotReused() { }
            public void Committed(int readVersion) { }
        }

        /// <summary>A checkpoint fails at different points, and then cannot end its structural scope.</summary>
        [Theory]
        [InlineData("before-commit-lock")]
        [InlineData("before-reclaim")]
        public void Failed_end_of_a_checkpoint_does_not_hide_why_it_failed(string at)
        {
            var first = new IOException("injected checkpoint failure");
            var release = new InvalidOperationException("injected end failure");
            var signals = new FailingSignals();
            using var engine = new LiteEngine(new EngineSettings
            {
                DataStream = new MemoryStream(), LogStream = new MemoryStream(), CoordinationSignals = signals,
                CheckpointStage = stage => { if (signals.Release != null && stage == at) throw first; }
            });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            signals.Release = release;

            var failure = Record.Exception(() => engine.Checkpoint());
            signals.Release = null;

            failure.Should().BeSameAs(first);
            Attached(failure, release, "LiteDB.CheckpointRelease");
            Record.Exception(() => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32)).ToString().Should().Contain(first.Message);
        }

        /// <summary>A statement fails while the caller loops over a result: the end of the loop does not replace that error.</summary>
        [Theory]
        [SharedLayouts("foreach")]
        [SharedLayouts("results")]
        [SharedLayouts("insert")]
        public void Dispose_of_another_result_does_not_replace_the_error_of_a_call(string call, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var first = new IOException("injected failure");
            var release = new IOException("injected close failure");
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var closes = 0;
                Exception inner = null;
                void Fail()
                {
                    var core = Core(engine);
                    core.SimulateDiskReadFail = core.SimulateDiskWriteFail = _ => throw first;
                    engine.OwnershipStage = stage => { if (stage == "core-closed" && Interlocked.Increment(ref closes) == 1) throw release; };
                }
                void Failing(Action action)
                {
                    inner = Record.Exception(action);
                    if (inner != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
                }
                if (call != "insert") db.BeginTrans().Should().BeTrue();

                var failure = Record.Exception(() =>
                {
                    if (call == "foreach")
                    {
                        foreach (var row in db.GetCollection("large").FindAll())
                        {
                            Fail();
                            Failing(() => db.GetCollection("large").Count("$.payload = 'x'"));
                        }
                    }
                    else
                    {
                        using var other = engine.Query("large", new Query { ForUpdate = call == "insert" });
                        using var another = engine.Query("large", new Query { ForUpdate = call == "insert" });
                        other.Read().Should().BeTrue();
                        another.Read().Should().BeTrue();
                        Fail();
                        if (call == "insert") Failing(() => db.GetCollection("rows").Insert(Row(20, 20000)));
                        else Failing(() => { while (another.Read()) { } });
                    }
                });

                closes.Should().BeGreaterThan(0);
                failure.Should().BeSameAs(inner);
                failure.ToString().Should().Contain(first.Message);
                Attached(failure, release, ReleaseKey);
                engine.OwnershipStage = null;
                db.Rollback();
                db.GetCollection("rows").Insert(Row(21));
                db.DropCollection("large");
            }
            file.Verify(21);
        }

        /// <summary>The thread that closes a stopped engine does not wait for itself, in a callback or with an idle handle.</summary>
        [Theory]
        [SharedLayouts("result")]
        [SharedLayouts("handle")]
        public void Close_of_a_stopped_engine_does_not_wait_for_itself(string open, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var engine = new SharedEngine(Sharing(file, oneFile));
            var db = new LiteDatabase(engine, disposeOnClose: false);
            if (open == "handle") db.BeginTransaction().GetCollection("rows").Insert(Row(20));
            else
            {
                db.BeginTrans().Should().BeTrue();
                var other = engine.Query("large", new Query());
                other.Read().Should().BeTrue();
                var disposed = 0;
                engine.OwnershipStage = stage => { if (stage == "core-closed" && disposed++ == 0) other.Dispose(); };
            }
            ((EngineState)Field(Core(engine), "_state")).Stop(new IOException("injected failure"));

            OnAnotherThread(() => Record.Exception(() => engine.Dispose()));

            using (var next = new LiteDatabase(file.Settings().Filename)) next.DropCollection("large");
            file.Verify();
        }
    }
}
