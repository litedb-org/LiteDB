using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Engine;
using LiteDB.Utils;
using Xunit;
using static LiteDB.Tests.InterruptedWait;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// An interrupt may make a call fail, or come back to its thread after the call. It must leave nothing
    /// behind that another thread waits for, and must not stop the engine (docs/rules/storage-ownership.md).
    /// Each test interrupts a thread where it waits for a lock that a release or a publication needs.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class InterruptedRelease_Tests : IDisposable
    {
        private readonly TempFile _file = new TempFile();

        public void Dispose()
        {
            UninterruptedLock.EntryInterrupted = null;
            _file.Dispose();
        }

        [Theory]
        [InlineData("lease")]
        [InlineData("pin")]
        public void A_reader_returns_its_lease_and_its_pin(string wait)
        {
            using var engine = this.Open();
            Insert(engine, 1);
            var locks = (LockService)Field(engine, "_locker");

            var outcome = Outcome(() =>
            {
                var reader = engine.Query("rows", new Query());
                reader.Read().Should().BeTrue();
                using var interrupted = Arm(wait == "lease" ? GateLock(engine) : IndexLock(engine));
                reader.Dispose();
                interrupted.ReturnedToCaller();
            });

            locks.TransactionsCount.Should().Be(0);
            engine.GetWalIndex().SnapshotCount.Should().Be(0);
            OnThread(() => engine.Rebuild(new RebuildOptions()));
            outcome.Should().BeNull("the call finishes and gets its interrupt back");
        }

        [Theory]
        [InlineData("lease")]
        [InlineData("pin")]
        [InlineData("collection")]
        public void A_rollback_finishes(string wait)
        {
            using var engine = this.Open();
            Insert(engine, 1);

            var outcome = Outcome(() =>
            {
                engine.BeginTrans().Should().BeTrue();
                Insert(engine, 2);
                using var interrupted = Arm(wait == "lease" ? GateLock(engine) : wait == "pin" ? IndexLock(engine)
                    : Field(((IDictionary)Field(Field(engine, "_locker"), "_collections"))["rows"], "_lock"));
                engine.Rollback().Should().BeTrue();
                interrupted.ReturnedToCaller();
            });

            OnThread(() => Insert(engine, 3));
            this.ColdRows(engine).Should().Equal(1, 3);
            outcome.Should().BeNull("the call finishes and gets its interrupt back");
        }

        [Fact]
        public void A_commit_finishes()
        {
            using var engine = this.Open();
            using var other = this.Open();
            Insert(engine, 1);

            var outcome = Outcome(() =>
            {
                using var interrupted = Arm(((DiskService)Field(engine, "_disk")).WalWriterLock);
                Insert(engine, 2);
                interrupted.ReturnedToCaller();
            });

            OnThread(() => Insert(other, 3));
            other.Dispose();
            this.ColdRows(engine).Should().Equal(1, 2, 3);
            outcome.Should().BeNull("the call finishes and gets its interrupt back");
        }

        [Fact]
        public void A_checkpoint_opens_the_transaction_gate_again()
        {
            using var engine = this.Open();
            Insert(engine, 1);
            var state = (EngineState)Field(engine, "_state");

            var outcome = Outcome(() =>
            {
                InterruptedWait interrupted = null;
                state.CheckpointStage = stage =>
                {
                    if (stage == "after-reclaim" && interrupted == null) interrupted = Arm(GateLock(engine));
                };
                engine.Checkpoint();
                state.CheckpointStage = null;
                using (interrupted) interrupted.ReturnedToCaller();
            });

            OnThread(() => Insert(engine, 2));
            this.ColdRows(engine).Should().Equal(1, 2);
            outcome.Should().BeNull("the call finishes and gets its interrupt back");
        }

        /// <summary>The data is in the log by then, so the checkpoint after it may not turn the commit into a failure.</summary>
        [Fact]
        public void A_commit_succeeds_when_its_checkpoint_waits_for_a_reader()
        {
            using var engine = this.Open();
            Insert(engine, 1);
            engine.Pragma(Pragmas.CHECKPOINT, 1);
            var gate = (TransactionGate)Field(Field(engine, "_locker"), "_transaction");
            using var reader = engine.Query("rows", new Query());
            reader.Read().Should().BeTrue();
            var waited = false;

            var outcome = Outcome(() =>
            {
                gate.ExclusiveWaitBegun = () => { waited = true; Thread.CurrentThread.Interrupt(); };
                Insert(engine, 2);
                Record.Exception(() => Thread.Sleep(1)).Should().BeOfType<ThreadInterruptedException>("the caller gets its interrupt back");
            });
            gate.ExclusiveWaitBegun = null;

            waited.Should().BeTrue();
            OnThread(() => Insert(engine, 3));
            outcome.Should().BeNull("the commit is saved");
            reader.Dispose();
            this.ColdRows(engine).Should().Equal(1, 2, 3);
        }

        [Fact]
        public void A_handle_call_ends_so_that_Dispose_returns()
        {
            var db = new LiteDatabase(_file.Filename);
            var engine = (LiteEngine)Field(db, "_engine");
            var calls = Field(Field(engine.GetMonitor(), "_handleOperations"), "_calls");
            ILiteTransaction transaction = null;
            InterruptedWait interrupted = null;
            IEnumerable<BsonDocument> Rows()
            {
                yield return Row(1);
                interrupted = Arm(calls);
            }

            var outcome = Outcome(() =>
            {
                transaction = db.BeginTransaction();
                transaction.GetCollection("rows").Insert(Rows()).Should().Be(1);
                using (interrupted) interrupted.ReturnedToCaller();
                transaction.Commit();
            });

            ((ICollection<HandleCallLifetime>)calls).Should().BeEmpty();
            OnThread(engine.Dispose);
            OnThread(db.Dispose);
            this.ColdRows().Should().Equal(1);
            outcome.Should().BeNull("the call finishes and gets its interrupt back");
        }

        [Fact]
        public void A_failed_open_lets_the_next_open_of_the_file_go_on()
        {
            using (var seed = this.Open()) Insert(seed, 1);
            Thread second = null;
            Exception refused = null;
            using var waits = new ManualResetEventSlim();
            InterruptedWait interrupted = null;
            DirectProcessHost.BeforeHostWait = _ => { if (Thread.CurrentThread == second) waits.Set(); };
            DirectProcessHost.BeforeHostConstruction = filename =>
            {
                if (filename != _file.Filename) return;
                DirectProcessHost.BeforeHostConstruction = null;
                second = new Thread(() => refused = Record.Exception(() => this.Open().Dispose())) { IsBackground = true };
                second.Start();
                waits.Wait(Bound).Should().BeTrue();
                interrupted = Arm(Gate);
                throw new IOException("injected");
            };
            try
            {
                var outcome = Outcome(() =>
                {
                    Record.Exception(() => this.Open()).Should().BeOfType<IOException>();
                    using (interrupted) interrupted.ReturnedToCaller();
                });
                second.Join(Bound).Should().BeTrue("an open that failed may not block the file");
                refused.Should().BeNull();
                outcome.Should().BeNull();
            }
            finally
            {
                DirectProcessHost.BeforeHostWait = null;
                DirectProcessHost.BeforeHostConstruction = null;
            }
        }

        [Fact]
        public void An_open_publishes_its_engine_so_that_somebody_closes_it()
        {
            using (var seed = this.Open()) Insert(seed, 1);
            InterruptedWait interrupted = null;
            Exception outcome;
            DirectProcessHost.BeforeHostConstruction = filename =>
            {
                if (filename != _file.Filename) return;
                DirectProcessHost.BeforeHostConstruction = null;
                interrupted = Arm(Gate);
            };
            try
            {
                outcome = Outcome(() =>
                {
                    LiteEngine engine = null;
                    Record.Exception(() => engine = this.Open());
                    using (interrupted) interrupted.ReturnedToCaller();
                    engine.Should().NotBeNull();
                    engine.Dispose();
                });
            }
            finally { DirectProcessHost.BeforeHostConstruction = null; }

            using (File.Open(_file.Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            outcome.Should().BeNull();
        }

        [Fact]
        public void A_statement_that_fails_before_its_pin_leaves_no_collection_locked()
        {
            using var engine = this.Open();
            Insert(engine, 1);
            var header = (HeaderPage)Field(engine, "_header");

            var outcome = Outcome(() =>
            {
                Exception error;
                using (var interrupted = Arm(header.PublicationLock)) error = Record.Exception(() => Insert(engine, 2));
                // Whether it goes on or fails is open. That it reports something else than the interrupt is not.
                if (error != null) error.Should().BeOfType<ThreadInterruptedException>();
                Record.Exception(() => Thread.Sleep(1));
            });

            engine.GetWalIndex().SnapshotCount.Should().Be(0);
            ((LockService)Field(engine, "_locker")).TransactionsCount.Should().Be(0);
            engine.Pragma(Pragmas.TIMEOUT, 2);
            OnThread(() => Insert(engine, 3));
            outcome.Should().BeNull();
        }

        [Fact]
        public void Dispose_waits_for_the_teardown_on_another_thread()
        {
            var engine = this.Open();
            Insert(engine, 1);
            engine.Insert("other", new[] { Row(1) }, BsonAutoId.Int32);
            engine.Checkpoint();
            var state = (EngineState)Field(engine, "_state");
            using var tearingDown = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            state.BeforeEmptyLogDelete = () => { tearingDown.Set(); goOn.Wait(Bound); };
            state.BeforePageRead = (_, __) => throw new IOException("injected");
            var failing = Task.Factory.StartNew(() => Record.Exception(() =>
            {
                using var reader = engine.Query("other", new Query());
                while (reader.Read()) { }
            }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            tearingDown.Wait(Bound).Should().BeTrue();

            Exception outcome = null, after = null;
            var closer = new Thread(() =>
            {
                outcome = Record.Exception(engine.Dispose);
                after = Record.Exception(() => Thread.Sleep(1));
            }) { IsBackground = true };
            using var goesOn = new ManualResetEventSlim();
            UninterruptedLock.EntryInterrupted = () => { if (Thread.CurrentThread == closer) goesOn.Set(); };
            closer.Start();
#if NETFRAMEWORK
            // This close runs in a finally block, where .NET Framework holds an interrupt back by itself.
            SpinWait.SpinUntil(() => (closer.ThreadState & ThreadState.WaitSleepJoin) != 0, Bound).Should().BeTrue();
            closer.Interrupt();
            closer.Join(200);
#else
            SpinWait.SpinUntil(() =>
            {
                if ((closer.ThreadState & ThreadState.WaitSleepJoin) != 0) closer.Interrupt();
                return goesOn.IsSet || !closer.IsAlive;
            }, Bound).Should().BeTrue("the closing thread is in state {0}", closer.ThreadState);
#endif
            var stillWaiting = closer.IsAlive;
            goOn.Set();

            stillWaiting.Should().BeTrue("the files still belong to the old engine");
            closer.Join(Bound).Should().BeTrue();
            failing.Wait(Bound).Should().BeTrue();
            UninterruptedLock.EntryInterrupted = null;
            this.ColdRows().Should().Equal(1);
            outcome.Should().BeNull();
            after.Should().BeOfType<ThreadInterruptedException>("the caller gets its interrupt back");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void An_interrupt_does_not_break_a_write_to_a_file(string password)
        {
            // On Windows the log is open for overlapped writes. FileStream waits for those like for a lock.
            using var engine = new LiteEngine(new EngineSettings { Filename = _file.Filename, Password = password });
            Insert(engine, 1);
            var acknowledged = new List<int> { 1 };
            var failures = new List<Exception>();

            var outcome = Outcome(() =>
            {
                for (var id = 2; id < 20; id++)
                {
                    Thread.CurrentThread.Interrupt();
                    var error = Record.Exception(() => Insert(engine, id));
                    if (error == null) acknowledged.Add(id); else failures.Add(error);
                    Thread.CurrentThread.Interrupt();
                    if (id % 3 == 0 && Record.Exception(() => { engine.Checkpoint(); }) is Exception failed) failures.Add(failed);
                }
                Record.Exception(() => Thread.Sleep(1));
            });

            failures.Where(error => !(error is ThreadInterruptedException)).Select(error => error.ToString()).Should().BeEmpty();
            OnThread(() => Insert(engine, 20));
            engine.Dispose();
            using var db = new LiteDatabase(new ConnectionString { Filename = _file.Filename, Password = password });
            db.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).Should().Contain(acknowledged).And.Contain(20);
            outcome.Should().BeNull();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_page_that_was_read_does_not_stay_in_state_loading(bool readFails)
        {
            using var engine = this.Open();
            Insert(engine, 1);
            var cache = ((DiskService)Field(engine, "_disk")).Cache;
            const long position = 1000 * Constants.PAGE_SIZE;

            var outcome = Outcome(() =>
            {
                InterruptedWait interrupted = null;
                var error = Record.Exception(() => cache.GetReadablePage(position, FileOrigin.Data, (_, __) =>
                {
                    interrupted = Arm(Field(cache, "_sync"));
                    if (readFails) throw new IOException("injected");
                }).Release());
                if (readFails) error.Should().BeOfType<IOException>(); else error.Should().BeNull();
                using (interrupted) interrupted.ReturnedToCaller();
            });

            cache.LoadingPages.Should().Be(0);
            OnThread(() => cache.GetReadablePage(position, FileOrigin.Data, (_, __) => { }).Release());
            outcome.Should().BeNull("the call finishes and gets its interrupt back");
        }

        /// <summary>On .NET Framework an interrupt can end the load of an assembly, the first step of an open. The
        /// close after it failed too, and the caller saw only that NullReferenceException.</summary>
        [Fact]
        public void An_open_that_fails_before_it_has_a_state_reports_its_own_error()
        {
#pragma warning disable SYSLIB0050 // the current one is missing on .NET Framework
            var engine = (LiteEngine)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(LiteEngine));
#pragma warning restore SYSLIB0050
            var error = new FileLoadException("interrupted");
            engine.Close(error).Should().Equal(error);
            GC.SuppressFinalize(engine);
        }

        private LiteEngine Open() => new LiteEngine(new EngineSettings { Filename = _file.Filename });

        private static object Gate => Field(typeof(DirectProcessHost), "Gate");

        private static object GateLock(LiteEngine engine) => Field(Field(Field(engine, "_locker"), "_transaction"), "_sync");

        private static object IndexLock(LiteEngine engine) => Field(engine.GetWalIndex(), "_indexLock");

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id };

        private static void Insert(LiteEngine engine, int id) => engine.Insert("rows", new[] { Row(id) }, BsonAutoId.Int32);

        private int[] ColdRows(LiteEngine close = null)
        {
            close?.Dispose();
            using var db = new LiteDatabase(_file.Filename);
            return db.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).ToArray();
        }
    }
}
