using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Tests.Issues.Issue2821SavedCommit_Tests;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A Dispose on another thread begins while a call commits (#2821): the answer of the call still says whether
    /// the commit is saved, and the close still finds a log that matches its index.
    /// </summary>
    [Trait("Category", "IoSafety")]
    [Collection(NativeFileSyncCollection.Name)]
    public class Issue2821Dispose_Tests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

        /// <summary>The whole close runs between the commit and its checkpoint, and its own checkpoint fails.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Commit_lost_by_the_checkpoint_of_a_Dispose_is_reported_as_failed(bool inMemory)
        {
            using var file = new SeededFile(null);
            using var data = new LimitedStream(long.MaxValue);
            using var engine = new LiteEngine(inMemory ? new EngineSettings { DataStream = data } : file.Settings(durable: false));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 1000;
            db.GetCollection("rows").Insert(Row(1));
            engine.Checkpoint();
            var failing = false;
            using var sync = new SyncErrno(path => failing && path == file.Log ? 5 : 0);
            var insert = AfterCommit(() => db.GetCollection("rows").Insert(Row(2)), () =>
            {
                failing = true;
                data.Limit = 0;
                engine.Dispose();
            });
            insert.Should().BeAssignableTo<IOException>();
            if (!inMemory) return;
            using var reopened = new LiteDatabase(new MemoryStream(data.ToArray()));
            reopened.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
        }

        /// <summary>A Dispose that begins during the checkpoint hides no commit that may be lost, and retries no failed sync.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Dispose_during_the_checkpoint(bool durable)
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var closing = new ManualResetEventSlim();
            State(engine).CloseBegun = closing.Set;
            var checkpointing = false;
            var hits = 0;
            Thread close = null;
            engine.CheckpointStage = stage => checkpointing = true;
            using (new SyncErrno(path =>
            {
                if (!checkpointing || path != file.Log) return 0;
                if (++hits > 1) return 0;
                close = new Thread(() => Record.Exception(engine.Dispose));
                close.Start();
                closing.Wait(Bound).Should().BeTrue();
                return 5;
            }))
            {
                var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
                close.Join(Bound).Should().BeTrue();
                if (durable) insert.Should().BeNull("the commit was synced before its checkpoint");
                else insert.Should().BeAssignableTo<IOException>("no sync covered the commit before one failed");
                hits.Should().Be(1, "the close does not sync the log again after a failed sync");
            }
            file.VerifyRows(1);
        }

        /// <summary>
        /// The same for a failed write or sync of the data file. The commit is saved in the log and reported so; the
        /// close leaves the log alone instead of copying it again through the handle that failed.
        /// </summary>
        [Theory]
        [InlineData(null, "sync")]
        [InlineData("secret", "sync")]
        [InlineData("secret", "write")]
        [InlineData("secret", "write-denied")]
        public void Dispose_while_the_checkpoint_fails_in_the_data_file(string password, string failure)
        {
            using var file = new SeededFile(password);
            file.Seed();
            using var events = new CheckpointEvents(file.Filename);
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var closing = new ManualResetEventSlim();
            State(engine).CloseBegun = closing.Set;
            var checkpointing = false;
            var uses = 0;
            Thread close = null;
            bool Fails()
            {
                if (!checkpointing || Interlocked.Increment(ref uses) > 1) return false;
                close = new Thread(() => Record.Exception(engine.Dispose));
                close.Start();
                closing.Wait(Bound).Should().BeTrue();
                return true;
            }
            engine.CheckpointStage = stage => checkpointing = true;
            if (failure != "sync") engine.SimulateDataWriteFail = page =>
            {
                if (Fails()) throw failure == "write" ? new IOException("full") : new UnauthorizedAccessException("denied");
            };
            using (new SyncErrno(path => failure == "sync" && path == file.Filename && Fails() ? 5 : 0))
            {
                db.GetCollection("rows").Insert(Row(1));
                close.Join(Bound).Should().BeTrue();
                uses.Should().Be(1, "nothing goes through the failed handle again");
                events.Messages.Should().ContainSingle();
            }
            file.VerifyRows(1);
        }

        /// <summary>A log in memory goes with the engine, also when a Dispose closes it during the failed checkpoint.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)] // the caller's stream has a fixed size
        public void Dispose_while_the_checkpoint_of_a_log_in_memory_fails(bool notSupported)
        {
            using var data = new LimitedStream(long.MaxValue);
            using var engine = new LiteEngine(new EngineSettings { DataStream = data });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 1;
            db.GetCollection("rows").Insert(Row(1));
            using var closing = new ManualResetEventSlim();
            State(engine).CloseBegun = closing.Set;
            using var answered = new ManualResetEventSlim();
            Thread close = null;
            engine.SimulateDataWriteFail = page =>
            {
                if (close == null)
                {
                    close = new Thread(() => Record.Exception(engine.Dispose));
                    close.Start();
                    closing.Wait(Bound).Should().BeTrue();
                }
                // The close must not decide the answer of the insert by failing before it.
                else if (Thread.CurrentThread == close) answered.Wait(Bound);
                throw notSupported ? new NotSupportedException("full") : new IOException("full");
            };
            var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(2)));
            answered.Set();
            insert.Should().NotBeNull();
            insert.Message.Should().Contain("full");
            close.Join(Bound).Should().BeTrue();
            using var reopened = new LiteDatabase(new MemoryStream(data.ToArray()));
            reopened.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
        }

        /// <summary>The checkpoint of a Dispose finds the log damaged: also a commit that was synced may be unreadable.</summary>
        [Fact]
        public void Damage_found_by_the_checkpoint_of_a_Dispose_is_not_hidden()
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var closing = false;
            engine.SimulateDataWriteFail = page =>
            {
                closing = State(engine).ClosedByDispose;
                throw new LiteException(LiteException.CHECKSUM_MISMATCH, "injected damage");
            };
            var insert = AfterCommit(() => db.GetCollection("rows").Insert(Row(1)), engine.Dispose);
            closing.Should().BeTrue("the checkpoint of the close found it");
            insert.Should().BeAssignableTo<LiteException>().Which.ErrorCode.Should().Be(LiteException.CHECKSUM_MISMATCH);
        }

        /// <summary>
        /// The checkpoint of the commit waits for that of a Dispose, which fails, and then does nothing itself: the
        /// commit still says what the other checkpoint made of it.
        /// </summary>
        [Theory]
        [InlineData("memory", false)]
        [InlineData("opted-out", false)]
        [InlineData("read-only", false)] // found by a write, before any sync
        [InlineData("damage", false)]
        [InlineData("durable", true)]
        public void Checkpoint_of_a_Dispose_fails_while_that_of_the_commit_waits(string mode, bool saved)
        {
            using var file = new SeededFile(null);
            using var data = new LimitedStream(long.MaxValue);
            using var engine = new LiteEngine(mode == "memory" ? new EngineSettings { DataStream = data } : file.Settings(durable: mode != "opted-out" && mode != "read-only"));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("rows").Insert(Row(1));
            engine.Checkpoint();
            db.CheckpointSize = 1;
            var writer = Thread.CurrentThread;
            Thread close = null;
            var failed = 0;
            void Fail()
            {
                failed++;
                // The commit's checkpoint is on its way to the locks that this one holds.
                SpinWait.SpinUntil(() => (writer.ThreadState & ThreadState.WaitSleepJoin) != 0, Bound).Should().BeTrue();
            }
            engine.SimulateDataWriteFail = page =>
            {
                if (Thread.CurrentThread != close || (mode != "memory" && mode != "damage")) return;
                Fail();
                throw mode == "memory" ? new IOException("disk full") : new LiteException(LiteException.CHECKSUM_MISMATCH, "injected damage");
            };
            State(engine).AtCrashPoint = point =>
            {
                if (mode != "read-only" || Thread.CurrentThread != close || point != "log-after-buffer-flush") return;
                Fail();
                throw new IOException("read-only file system", Issue2821FailedSync_Tests.ReadOnlyCode);
            };
            using var reached = new ManualResetEventSlim();
            engine.CheckpointStage = stage =>
            {
                if (stage != "before-commit-lock" || Thread.CurrentThread != writer || close != null) return;
                close = new Thread(() => Record.Exception(engine.Dispose));
                State(engine).CheckpointStage = other => { if (Thread.CurrentThread == close && other == "before-index-lock") reached.Set(); };
                close.Start();
                reached.Wait(Bound).Should().BeTrue();
            };
            using (new SyncErrno(path =>
            {
                if (Thread.CurrentThread != close || path != file.Log || (mode != "opted-out" && mode != "durable")) return 0;
                Fail();
                return 5;
            }))
            {
                var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(2)));
                close.Join(Bound).Should().BeTrue();
                failed.Should().Be(1);
                if (saved) insert.Should().BeNull();
                else insert.Should().NotBeNull();
            }
        }

        /// <summary>Control: the close saved the commit, or the commit was synced before it.</summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public void Commit_kept_beside_a_Dispose_is_reported_as_saved(bool inMemory, bool failing)
        {
            using var file = new SeededFile(null);
            using var data = new LimitedStream(long.MaxValue);
            using var engine = new LiteEngine(inMemory ? new EngineSettings { DataStream = data } : file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 1000;
            using (new SyncErrno(path => failing && State(engine).Disposed && path == file.Log ? 5 : 0))
                AfterCommit(() => db.GetCollection("rows").Insert(Row(0)), engine.Dispose).Should().BeNull();
            if (!inMemory) file.VerifyRows();
            else using (var reopened = new LiteDatabase(new MemoryStream(data.ToArray())))
                reopened.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(0);
        }

        /// <summary>
        /// A commit that creates a collection syncs the log itself. When the Dispose begins before that sync, the
        /// call fails, but the log holds the whole transaction: the close must know it, or its checkpoint takes
        /// the log for damaged.
        /// </summary>
        [Fact]
        public void Dispose_before_the_sync_of_a_new_collection_checkpoints_the_log()
        {
            using var file = new SeededFile(null);
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("rows").Insert(Row(0));
            var state = State(engine);
            Thread close = null;
            Exception closed = null;
            var errors = -1;
            state.AtCrashPoint = point =>
            {
                if (point != "wal-confirmation-after-write" || close != null) return;
                close = new Thread(() => closed = Record.Exception(() => errors = engine.Close().Count));
                close.Start();
                SpinWait.SpinUntil(() => state.Disposed, Bound).Should().BeTrue();
            };
            var insert = Record.Exception(() => db.GetCollection("fresh").Insert(Row(1)));
            close.Join(Bound).Should().BeTrue();
            closed.Should().BeNull();
            errors.Should().Be(0, "the close's checkpoint finds a log that matches its index");
            if (insert != null) insert.Should().BeOfType<LiteException>().Which.Message.Should().Contain("while a commit was running");
            engine.Dispose();
            using var reopened = file.Open(ConnectionType.Direct);
            reopened.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(0);
            if (insert == null) reopened.GetCollection("fresh").Count().Should().Be(1);
        }

        private static Exception AfterCommit(Action write, Action other)
        {
            var writer = Thread.CurrentThread;
            TransactionService.AfterCommitStateSet = transaction =>
            {
                if (Thread.CurrentThread != writer) return;
                TransactionService.AfterCommitStateSet = null;
                var thread = new Thread(() => Record.Exception(other)) { IsBackground = true };
                thread.Start();
                thread.Join(Bound).Should().BeTrue();
            };
            try { return Record.Exception(write); }
            finally { TransactionService.AfterCommitStateSet = null; }
        }

        private static EngineState State(LiteEngine engine) => (EngineState)typeof(LiteEngine)
            .GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);

        /// <summary>A close that began keeps the engine from recording what ends the checkpoint: only that says what is lost.</summary>
        [Theory]
        [InlineData("damage", true)]
        [InlineData("gone", false)]
        public void Dispose_begins_and_then_the_checkpoint_of_the_commit_fails(string failure, bool durable)
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var closing = new ManualResetEventSlim();
            using var answered = new ManualResetEventSlim();
            var bound = TimeSpan.FromSeconds(30);
            State(engine).CloseBegun = () => { closing.Set(); answered.Wait(bound); };
            Exception injected = failure == "damage"
                ? new LiteException(LiteException.CHECKSUM_MISMATCH, "injected damage")
                : Issue2821FailedSync_Tests.CannotWrite("gone");
            Thread close = null;
            void Fail()
            {
                if (close != null) return;
                close = new Thread(() => Record.Exception(engine.Dispose));
                close.Start();
                closing.Wait(bound).Should().BeTrue();
                throw injected;
            }
            if (failure == "damage") engine.SimulateDataWriteFail = page => Fail();
            else engine.CheckpointStage = stage => { if (stage == "before-index-lock") Fail(); };
            var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
            answered.Set();
            close.Join();
            insert.Should().BeSameAs(injected);
        }
    }
}
