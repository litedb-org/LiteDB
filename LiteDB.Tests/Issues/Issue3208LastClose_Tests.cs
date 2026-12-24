using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// The last database of a file closes while a call runs. The files go under that call, so what it runs
    /// into depends on the moment; what it reports may not.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class Issue3208LastClose_Tests : IDisposable
    {
        private const int Rows = 10;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
        private readonly TempFile _file = new TempFile();

        public void Dispose() => _file.Dispose();

        public static IEnumerable<object[]> Commits() =>
            from two in new[] { false, true }
            from password in new[] { null, "secret" }
            from durable in new[] { false, true }
            from call in new[] { "insert", "transaction" }
            select new object[] { two, password, durable, call };

        [Theory]
        [MemberData(nameof(Commits))]
        public void A_saved_commit_is_reported_as_saved(bool two, string password, bool durable, string call)
        {
            // The first Dispose cuts the call off while it commits; the last one takes the files from the
            // checkpoint that follows the commit.
            var engine = this.Open(password, durable);
            engine.Insert("rows", Enumerable.Range(1, Rows).Select(id => Row(id)), BsonAutoId.Int32);
            engine.Pragma(Pragmas.CHECKPOINT, 3);
            engine.Checkpoint();
            var last = two ? this.Open(password, durable) : engine;
            var state = (EngineState)Field(engine, "_state");
            var caller = Thread.CurrentThread;
            var disposals = 0;
            if (two) state.SimulateDiskWriteFail = _ =>
            {
                state.SimulateDiskWriteFail = null;
                disposals++;
                OnAnotherThread(engine.Dispose);
            };
            state.CheckpointStage = stage =>
            {
                if (stage != "before-commit-lock" || Thread.CurrentThread != caller) return;
                state.CheckpointStage = null;
                disposals++;
                OnAnotherThread(last.Dispose);
            };

            Action save = () =>
            {
                if (call == "transaction") engine.BeginTrans().Should().BeTrue();
                engine.Insert("rows", Enumerable.Range(1000, Rows).Select(id => Row(id, 6000)), BsonAutoId.Int32).Should().Be(Rows);
                if (call == "transaction") engine.Commit().Should().BeTrue();
            };
            save.Should().NotThrow();

            disposals.Should().Be(two ? 2 : 1);
            this.Saved(password).Should().Be(2 * Rows);
        }

        [Theory]
        [InlineData("insert", false)]
        [InlineData("insert", true)]
        [InlineData("transaction", false)]
        [InlineData("transaction", true)]
        public void A_commit_that_the_beginning_close_overtakes_never_says_it_was_undone(string call, bool newPages)
        {
            var engine = this.Open();
            engine.Insert("rows", Enumerable.Range(1, Rows).Select(id => Row(id)), BsonAutoId.Int32);
            var last = this.Open();
            var state = (EngineState)Field(engine, "_state");
            using var begun = new ManualResetEventSlim();
            using var answered = new ManualResetEventSlim();
            Task closing = null;
            state.CloseBegun = () =>
            {
                begun.Set();
                answered.Wait(Bound);
            };
            state.SimulateDiskWriteFail = _ =>
            {
                state.SimulateDiskWriteFail = null;
                OnAnotherThread(engine.Dispose);
                closing = Task.Factory.StartNew(last.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                // No transaction is closed yet, but every write is refused, also a rollback's.
                begun.Wait(Bound).Should().BeTrue();
            };

            Exception error;
            try
            {
                error = Record.Exception(() =>
                {
                    if (call == "transaction") engine.BeginTrans();
                    engine.Insert("rows", Enumerable.Range(1000, Rows).Select(id => Row(id, newPages ? 6000 : 5)), BsonAutoId.Int32);
                    if (call == "transaction") engine.Commit();
                });
            }
            finally
            {
                answered.Set();
            }

            closing.Wait(Bound).Should().BeTrue();
            this.Saved().Should().Be(2 * Rows, "the commit was in the log");
            if (error is LiteException refused) refused.Message.Should().Contain("while a commit was running");
            else if (error != null) error.Should().BeOfType<System.IO.IOException>("it says that the outcome is unknown");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_write_that_waits_for_a_collection_ends_with_the_close(bool last)
        {
            // Nobody can complete the idle transaction any more, and the lock timeout is a minute.
            var engine = this.Open();
            using var other = last ? null : this.Open();
            engine.BeginTrans().Should().BeTrue();
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            var waiting = Task.Factory.StartNew(() => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            waiting.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("the collection is locked");

            OnAnotherThread(engine.Dispose);

            CutOff(() =>
            {
                try { waiting.Wait(Bound).Should().BeTrue("the collection was free as soon as the database closed"); }
                catch (AggregateException ex) { throw ex.InnerException; }
            });
            other?.Dispose();
            this.Saved().Should().Be(0);
        }

        public static IEnumerable<object[]> Calls() =>
            from password in new[] { null, "secret" }
            from call in new[] { "query", "insert", "begin", "handle" }
            from moment in new[] { "created", "publishing", "published", "reading" }
            where moment != "reading" || call == "query" || call == "insert"
            select new object[] { password, call, moment };

        [Theory]
        [MemberData(nameof(Calls))]
        public void A_call_under_which_the_last_database_closes_says_so(string password, string call, string moment)
        {
            using (var seed = this.Open(password)) seed.Insert("rows", Enumerable.Range(1, 200).Select(id => Row(id)), BsonAutoId.Int32);
            var engine = this.Open(password);
            var monitor = engine.GetMonitor();
            var registry = (TransactionRegistry)Field(monitor, "_transactions");
            var state = (EngineState)Field(engine, "_state");
            var closed = false;
            void Close()
            {
                closed = true;
                OnAnotherThread(engine.Dispose);
            }
            if (moment == "created") monitor.BeforeTransactionRegistration = Close;
            else if (moment == "reading") state.BeforePageRead = (_, __) => { state.BeforePageRead = null; Close(); };
            else registry.RegistrationStage = stage => { if (stage == moment) { registry.RegistrationStage = null; Close(); } };
            // A handle's transaction is created without the hook of the others.
            if (moment == "created" && call == "handle") ((LockService)Field(engine, "_locker")).BeforeTransactionAdmission = Close;

            CutOff(() =>
            {
                if (call == "query") using (var reader = engine.Query("rows", new Query())) while (reader.Read()) { }
                if (call == "insert") engine.Insert("rows", new[] { Row(1000) }, BsonAutoId.Int32);
                if (call == "begin") { engine.BeginTrans(); engine.Commit(); }
                if (call == "handle") using (var database = new LiteDatabase(engine, disposeOnClose: false)) database.BeginTransaction();
            });

            closed.Should().BeTrue();
            this.Saved(password).Should().Be(200);
        }

        [Fact]
        public void Every_use_of_a_disposed_database_gets_the_same_answer()
        {
            using var other = this.Open();
            var database = new LiteDatabase(_file.Filename);
            database.Dispose();

            CutOff(() => database.BeginTransaction());
            CutOff(() => database.BeginTrans());
            CutOff(() => database.GetCollection("rows").Count());
            CutOff(() => database.Checkpoint());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failure_of_an_open_engine_keeps_its_name(bool checksum)
        {
            using (var seed = this.Open()) seed.Insert("rows", Enumerable.Range(1, 200).Select(id => Row(id)), BsonAutoId.Int32);
            using var engine = this.Open();
            var state = (EngineState)Field(engine, "_state");
            var failure = checksum ? new PageChecksumException(FileOrigin.Data, 0) : (Exception)new System.IO.IOException("injected");
            state.BeforePageRead = (_, __) => throw failure;

            foreach (var attempt in new[] { "first", "after the engine stopped" })
            {
                var error = Record.Exception(() => { using var reader = engine.Query("rows", new Query()); while (reader.Read()) { } });
                if (checksum) error.Should().BeOfType<PageChecksumException>(attempt);
                else error.Should().BeOfType<System.IO.IOException>(attempt).Which.Message.Should().EndWith("injected");
            }
            state.Stopped.Should().BeTrue();
        }

        private static void CutOff(Action call) =>
            call.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);

        private int Saved(string password = null)
        {
            using var cold = this.Open(password);
            using var reader = cold.Query("rows", new Query());
            var rows = 0;
            while (reader.Read()) rows++;
            return rows;
        }

        private static void OnAnotherThread(Action action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                .Wait(Bound).Should().BeTrue("nothing here may wait for the call that is paused");

        private LiteEngine Open(string password = null, bool durable = true) => new LiteEngine(
            new EngineSettings { Filename = _file.Filename, Password = password, DurableCommits = durable });

        private static BsonDocument Row(int id, int length = 200) =>
            new BsonDocument { ["_id"] = id, ["payload"] = new string('x', length) };

        private static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    }
}
