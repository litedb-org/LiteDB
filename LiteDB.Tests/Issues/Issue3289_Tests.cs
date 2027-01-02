using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Internals;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A commit changes the shared header and its write fails once. Whoever waited for the header meanwhile must
    /// neither save nor see that change.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public sealed class Issue3289_Tests : IDisposable
    {
        private const int Rows = 20;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        // How long the failing call stays where the fault let the other one overtake it. Fixed, it only waits this out.
        private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(500);

        private readonly string _folder = Path.Combine(Path.GetTempPath(), "litedb-3289-" + Guid.NewGuid().ToString("N"));

        public Issue3289_Tests() => Directory.CreateDirectory(_folder);

        public void Dispose() => Directory.Delete(_folder, true);

        public static IEnumerable<object[]> Commits()
        {
            foreach (var change in new[] { "create", "drop", "rename", "pragma", "delete" })
            foreach (var next in new[] { "create", "grow" })
            {
                yield return new object[] { change, next, null, true, true };
            }
            foreach (var change in new[] { "create", "drop", "delete" })
            {
                yield return new object[] { change, "create", "secret", true, true };
                yield return new object[] { change, "grow", null, false, true };
                yield return new object[] { change, "create", null, true, false };
                yield return new object[] { change, "grow", "secret", true, false };
            }
        }

        [Theory]
        [MemberData(nameof(Commits))]
        public void The_next_commit_does_not_save_what_a_failed_one_changed(string change, string next, string password, bool durable, bool ioFailure)
        {
            Exception failure = null, answer = null;
            var failed = false;
            using (var engine = this.Open(password, durable))
            using (var ready = new ManualResetEventSlim())
            using (var go = new ManualResetEventSlim())
            {
                Seed(engine);
                var other = OnAnotherThread(() =>
                {
                    engine.BeginTrans();
                    if (next == "create") engine.Insert("next", new[] { Row(1) }, BsonAutoId.Int32);
                    else engine.Insert("rows", Enumerable.Range(100, Rows).Select(Row), BsonAutoId.Int32);
                    ready.Set();
                    go.Wait(Bound).Should().BeTrue();
                    engine.Commit();
                });
                ready.Wait(Bound).Should().BeTrue();

                var thread = Environment.CurrentManagedThreadId;
                engine.SimulateDiskWriteFail = page =>
                {
                    if (failed || Environment.CurrentManagedThreadId != thread || page.ReadUInt32(BasePage.P_PAGE_ID) != 0) return;
                    failed = true;
                    go.Set();
                    Thread.Sleep(50); // the other commit reaches the header lock
                    void overtake() => other.Wait(Window);
                    throw ioFailure ? new LateIOException(overtake) : (Exception)new LateException(overtake);
                };
                failure = Record.Exception(() => Change(engine, change));
                State(engine).Disposed.Should().BeTrue("the failed call itself closes the files");
                answer = other.Result;
            }

            failed.Should().BeTrue();
            (failure is LateIOException || failure is LateException).Should().BeTrue("the failed commit reports its own failure: {0}", failure);
            answer.Should().NotBeNull("the engine stopped before the next commit got the header");

            using var db = new LiteDatabase(this.Open(password, durable));
            db.GetCollectionNames().OrderBy(x => x).Should().Equal("old", "rows");
            db.UserVersion.Should().Be(0);
            db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x).Should().Equal(Enumerable.Range(1, Rows));
            db.GetCollection("old").FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x).Should().Equal(Enumerable.Range(1, Rows));

            // No page is both free and used.
            db.GetCollection("later").Insert(Enumerable.Range(1, 3 * Rows).Select(Row));
            db.Checkpoint();
            foreach (var name in new[] { "rows", "old" })
                db.GetCollection(name).FindAll().Count(x => x["text"].AsString == Row(x["_id"].AsInt32)["text"].AsString).Should().Be(Rows);
            db.GetCollection("later").Count().Should().Be(3 * Rows);
        }

        /// <summary>A reader waits for the collection map: an unfinished drop must not look like an empty collection.</summary>
        [Theory]
        [InlineData("rows")]
        [InlineData("list")]
        [InlineData("names")]
        [InlineData("handle")]
        public void A_waiting_reader_does_not_see_what_a_failed_commit_changed(string read)
        {
            using var engine = this.Open(null, true);
            Seed(engine);
            using var readFirst = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            List<BsonValue> seen = null;
            using var database = new LiteDatabase(engine, disposeOnClose: false);
            var reader = OnAnotherThread(() =>
            {
                using var transaction = read == "handle" ? database.BeginTransaction() : null;
                readFirst.Set();
                go.Wait(Bound).Should().BeTrue();
                seen = read switch
                {
                    "names" => engine.GetCollectionNames().Select(x => new BsonValue(x)).ToList(),
                    "handle" => transaction.GetCollectionNames().Select(x => new BsonValue(x)).ToList(),
                    _ => Read(engine, read)
                };
            });
            readFirst.Wait(Bound).Should().BeTrue();
            void overtake() => reader.Wait(Window);
            State(engine).CloseBegun = overtake;
            engine.SimulateDiskWriteFail = page =>
            {
                if (page.ReadUInt32(BasePage.P_PAGE_ID) != 0) return;
                engine.SimulateDiskWriteFail = null;
                go.Set();
                Thread.Sleep(200); // the reader reaches the map
                throw new LateIOException(overtake);
            };

            Record.Exception(() => engine.DropCollection("old")).Should().BeOfType<LateIOException>();

            reader.Wait(Bound).Should().BeTrue();
            if (seen == null) reader.Result.Should().BeAssignableTo<IOException>();
            else if (read == "rows") seen.Count.Should().Be(Rows);
            else seen.Should().Contain("old");
        }

        /// <summary>
        /// The data sync that ends a checkpoint fails after the log's next salt is set. A call that waited for the
        /// checkpoint must report that failure, not a damaged log.
        /// </summary>
        [Fact]
        public void A_call_that_waited_for_a_failed_checkpoint_reports_no_damage()
        {
            using var engine = this.Open(null, true);
            Seed(engine);
            Task<Exception> waiting = null;
            var syncs = 0;
            State(engine).CheckpointOutcome = _ => waiting?.Wait(Window);
            NativeFileSync.SimulateErrno = path =>
            {
                if (Path.GetFileName(path) != "test.db" || ++syncs != 2) return 0; // 1: the copied pages, 2: the header with the next salt
                waiting = OnAnotherThread(() => engine.Insert("rows", new[] { Row(500) }, BsonAutoId.Int32));
                Thread.Sleep(100); // it reaches the checkpoint's lock
                return 5;
            };
            try { Assert.ThrowsAny<IOException>(() => engine.Checkpoint()); }
            finally { NativeFileSync.SimulateErrno = null; }

            waiting.Result.Should().BeAssignableTo<IOException>();
            waiting.Result.InnerException.Should().BeAssignableTo<IOException>("the failed sync is the cause: {0}", waiting.Result);
        }

        private static void Change(LiteEngine engine, string change)
        {
            switch (change)
            {
                case "create": engine.Insert("fresh", new[] { Row(1) }, BsonAutoId.Int32); break;
                case "drop": engine.DropCollection("old"); break;
                case "rename": engine.RenameCollection("old", "renamed"); break;
                case "pragma": engine.Pragma(Pragmas.USER_VERSION, 7); break;
                case "delete": engine.Delete("old", Enumerable.Range(1, Rows).Select(x => new BsonValue(x))); break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
        }

        private static List<BsonValue> Read(LiteEngine engine, string read)
        {
            var values = new List<BsonValue>();
            using var reader = engine.Query(read == "rows" ? "old" : "$cols", new Query());
            while (reader.Read()) values.Add(reader.Current[read == "rows" ? "_id" : "name"]);
            return values;
        }

        private LiteEngine Open(string password, bool durable) => new LiteEngine(new EngineSettings
        {
            Filename = Path.Combine(_folder, "test.db"), Password = password, DurableCommits = durable,
            CheckpointSyncs = 4 // other modes have no second data sync
        });

        private static void Seed(LiteEngine engine)
        {
            engine.Insert("rows", Enumerable.Range(1, Rows).Select(Row), BsonAutoId.Int32);
            engine.Insert("old", Enumerable.Range(1, Rows).Select(Row), BsonAutoId.Int32);
        }

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["text"] = new string((char)('a' + id % 26), 3000) };

        private static Task<Exception> OnAnotherThread(Action action) => Task.Factory.StartNew(() => Record.Exception(action),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private static EngineState State(LiteEngine engine) => (EngineState)typeof(LiteEngine)
            .GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(engine);

        /// <summary>The engine reads the message when it records the failure, before it stops: that is the window.</summary>
        private sealed class LateIOException : IOException
        {
            private Action _read;
            internal LateIOException(Action read) : base("No space left on device", 28) => _read = read;
            public override string Message { get { Interlocked.Exchange(ref _read, null)?.Invoke(); return base.Message; } }
        }

        private sealed class LateException : Exception
        {
            private Action _read;
            internal LateException(Action read) : base("injected") => _read = read;
            public override string Message { get { Interlocked.Exchange(ref _read, null)?.Invoke(); return base.Message; } }
        }
    }
}
