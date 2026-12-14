#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    /// <summary>
    /// Idle checkpoint test K8 (design v2.1 section 3.2): another thread's open transaction is discarded
    /// at Dispose and never reaches the files, on every idle path. The path depends on when the owner
    /// thread's pin close runs relative to Dispose, so each schedule is forced.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerDiscardedTransaction_Tests : SharedLingerDutyFixture
    {
        // K8. Another thread's open transaction is discarded and never reaches the files. Which idle
        // path runs depends on when the transaction's owner thread ends relative to Dispose, so each
        // path is forced: here the owner is still alive when the idle step looks at the tenure.
        [OneFileTheory]
        [InlineData(Lingering)]
        [InlineData(0)]
        public void Open_transaction_of_another_thread_is_discarded_as_without_linger(int linger)
        {
            SharedMemoryReaderTable table = null;
            using var owner = new TransactionOwner(this, linger);
            table = Engine(owner.Db).MappedReaderTable;
            var stages = IdleStages(() => owner.Db.Dispose());
            owner.Exit();
            // The tenure is busy with the live owner's transaction: it is not taken over.
            if (linger == 0) stages.Should().BeEmpty();
            else stages.Should().Equal("due", "skip:no-tenure");
            this.TransactionDiscarded(table, lingers: false);
        }

        // K8, the owner exited and its pin's close (which discards the transaction with its core) has
        // started but not finished: the transaction is still recorded, so the idle step does not even try
        // to reacquire the tenure (CanPin), and Dispose's close waits for the discarding close.
        [OneFileFact]
        public void Exited_transaction_owner_whose_discarding_close_runs_is_not_overtaken_by_the_idle_step()
        {
            using var owner = new TransactionOwner(this, Lingering);
            var table = Engine(owner.Db).MappedReaderTable;
            using var closing = new ManualResetEventSlim();
            using var hold = new ManualResetEventSlim();
            var held = 0;
            Engine(owner.Db).OwnershipStage = stage =>
            {
                if (stage != "before-tenure-close" || Interlocked.Exchange(ref held, 1) != 0) return;
                closing.Set();
                hold.Wait(TimeSpan.FromSeconds(30));
            };
            owner.Exit();
            closing.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the holder starts the exited owner's close");
            var endedAtSkip = true;
            var stages = IdleStages(() => owner.Db.Dispose(), stage =>
            {
                if (stage != "skip:no-tenure") return;
                endedAtSkip = owner.TransactionPin.WaitEnded(TimeSpan.Zero);
                hold.Set();
            });
            stages.Should().Equal("due", "skip:no-tenure");
            endedAtSkip.Should().BeFalse("the step decided while the discarding close was held");
            this.TransactionDiscarded(table, lingers: false);
        }

        // K8, the owner exited and its pin's close already discarded the transaction with its core: the
        // idle step reacquires main on a fresh core and checkpoints only committed work.
        [OneFileFact]
        public void Exited_transaction_owner_whose_transaction_was_discarded_lets_the_idle_step_checkpoint()
        {
            using var owner = new TransactionOwner(this, Lingering);
            var table = Engine(owner.Db).MappedReaderTable;
            owner.Exit();
            owner.TransactionPin.WaitEnded(TimeSpan.FromSeconds(30)).Should().BeTrue("the holder ends the exited owner's pin");
            LiteEngine entered = null;
            var discardedFirst = false;
            var stages = IdleStages(() => owner.Db.Dispose(), stage =>
            {
                if (stage != "entered") return;
                entered = Core(Engine(owner.Db));
                discardedFirst = Field<EngineState>(owner.TransactionCore, "_state").Disposed;
            });
            stages.Should().Equal("due", "reacquire", "entered", "checkpointed");
            discardedFirst.Should().BeTrue("the transaction's core was closed before the step entered");
            entered.Should().NotBeNull().And.NotBeSameAs(owner.TransactionCore, "the checkpoint runs on a fresh core");
            // The checkpoint emptied the WAL: the participant is clean and lingers.
            this.TransactionDiscarded(table, lingers: true);
        }

        private const string Uncommitted = "uncommitted";

        // A transaction page limit far below the transaction's size makes it spill its dirty pages into
        // the WAL as unconfirmed pages before it ends, so the file checks below are not met trivially.
        private const int SpillPageLimit = 4;
        private const int UncommittedRows = 298;

        /// <summary>What every K8 schedule must leave: the WAL empty, the data file alone complete, and the
        /// discarded transaction's rows (spilled into the WAL before Dispose) in neither file: no checkpoint
        /// copied an unconfirmed page. Without an idle checkpoint the participant closes; after one it is
        /// clean and lingers.</summary>
        private void TransactionDiscarded(SharedMemoryReaderTable table, bool lingers)
        {
            if (lingers) table.Idle.Should().BeTrue();
            else table.Closed.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved");
            foreach (var file in new[] { Filename, Log }.Where(File.Exists))
                System.Text.Encoding.UTF8.GetString(TempFile.ReadAllBytesShared(file)).Should()
                    .NotContain(Uncommitted, $"{Path.GetFileName(file)} never holds the discarded rows");
        }

        /// <summary>
        /// A database with one committed row and an open transaction begun on a worker thread that stays
        /// alive until <see cref="Exit"/>. The transaction's uncommitted rows are already in the WAL (as
        /// unconfirmed pages; asserted). Keeps the transaction's pin and core.
        /// </summary>
        private sealed class TransactionOwner : IDisposable
        {
            private readonly ManualResetEventSlim _go = new ManualResetEventSlim();
            private readonly Thread _worker;
            public readonly LiteDatabase Db;
            public LiteEngine TransactionCore;
            public SharedMutexPin TransactionPin;

            public TransactionOwner(SharedLingerDiscardedTransaction_Tests test, int linger)
            {
                var connection = test.Connection(linger);
                connection.TransactionPageLimit = SpillPageLimit;
                Db = new LiteDatabase(connection);
                Db.GetCollection("docs").Insert(Row(1));
                var engine = Engine(Db);
                using var ready = new ManualResetEventSlim();
                Exception failure = null;
                _worker = new Thread(() =>
                {
                    try
                    {
                        Db.BeginTrans();
                        Db.GetCollection("docs").Insert(Enumerable.Range(2, UncommittedRows)
                            .Select(id => Row(id, Uncommitted + new string('x', 900))));
                        TransactionCore = Core(engine);
                        TransactionPin = Field<SharedMutexPin>(engine, "_pin");
                    }
                    catch (Exception ex) { failure = ex; }
                    ready.Set();
                    _go.Wait(TimeSpan.FromSeconds(60));
                });
                _worker.Start();
                ready.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                failure.Should().BeNull();
                TransactionCore.Should().NotBeNull();
                TransactionPin.Should().NotBeNull();
                System.Text.Encoding.UTF8.GetString(TempFile.ReadAllBytesShared(test.Log)).Should()
                    .Contain(Uncommitted, "the open transaction spilled its rows into the WAL before Dispose");
            }

            /// <summary>The owner thread returns, leaving its transaction open.</summary>
            public void Exit()
            {
                _go.Set();
                _worker.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
            }

            public void Dispose()
            {
                Engine(Db).OwnershipStage = null;
                _go.Set();
                _worker.Join(TimeSpan.FromSeconds(30));
                Db.Dispose();
                _go.Dispose();
            }
        }
    }
}
#endif
