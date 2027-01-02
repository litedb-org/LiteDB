using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>How a transaction that was cut off ends: what is written, in which order, and what is said.</summary>
    public partial class Issue3208_Tests
    {
        [Fact]
        public void A_write_that_is_cut_off_after_its_last_document_does_not_commit()
        {
            // Nothing but the commit itself still looks at the transaction.
            IEnumerable<BsonDocument> Documents()
            {
                yield return Row(1000);
                OnAnotherThread(_peer.Dispose);
            }

            CutOff(() => _peer.Insert("rows", Documents(), BsonAutoId.Int32));

            this.OnlyThePeerEnded();
        }

        [Fact]
        public void A_cut_off_transaction_keeps_its_lease_until_it_is_rolled_back()
        {
            _peer.BeginTrans();
            _peer.Insert("rows", Enumerable.Range(1000, 5).Select(id => Row(id, 5000)), BsonAutoId.Int32);
            using var rollback = new ManualResetEventSlim();
            using var checkedLease = new ManualResetEventSlim();
            AtNextLogWrite(_peer, () =>
            {
                rollback.Set();
                checkedLease.Wait(Bound);
            });

            var closing = Task.Factory.StartNew(_peer.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                rollback.Wait(Bound).Should().BeTrue("the changed pages go back to the free list");
                Locker.TransactionsCount.Should().Be(1, "exclusive access beside this rollback could replace the file");
                // Its own thread is free already.
                _survivor.BeginTrans().Should().BeTrue();
            }
            finally
            {
                checkedLease.Set();
            }

            closing.Wait(Bound).Should().BeTrue();
            _survivor.Rollback().Should().BeTrue();
            this.OnlyThePeerEnded();
        }

        [Fact]
        public void A_rollback_that_fails_without_an_io_error_stops_the_host_too()
        {
            _peer.BeginTrans();
            _peer.Insert("rows", Enumerable.Range(1000, 5).Select(id => Row(id, 5000)), BsonAutoId.Int32);
            var reader = _peer.Query("rows", new Query());
            this.AtNextPageRead(() =>
            {
                OnAnotherThread(_peer.Dispose);
                AtNextLogWrite(_peer, () => throw new InvalidOperationException("injected"));
            });

            reader.Invoking(r => { while (r.Read()) { } }).Should().Throw<InvalidOperationException>().WithMessage("injected");

            _survivor.Invoking(e => e.Query("rows", new Query())).Should().Throw<LiteException>().WithMessage("*injected*");
            _survivor.Dispose();
            using var cold = this.Open();
            Ids(cold).Should().Equal(Enumerable.Range(1, Rows));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_commit_that_fails_because_the_last_database_closes_says_that_it_was_running(bool transaction)
        {
            _survivor.Dispose();
            var state = (EngineState)Field(_peer, "_state");
            Task closing = null;
            if (transaction)
            {
                _peer.BeginTrans();
                _peer.Insert("rows", new[] { Row(1000) }, BsonAutoId.Int32);
            }
            AtNextLogWrite(_peer, () =>
            {
                closing = Task.Run(_peer.Dispose);
                SpinWait.SpinUntil(() => state.Disposed, Bound).Should().BeTrue();
                throw new InvalidOperationException("a service of the closed engine");
            });

            Action commit = () =>
            {
                if (transaction) _peer.Commit();
                else _peer.Insert("rows", new[] { Row(1000) }, BsonAutoId.Int32);
            };

            var error = commit.Should().Throw<LiteException>().Which;
            error.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            error.Message.Should().Contain("while a commit was running").And.NotContain("were rolled back");
            closing.Wait(Bound).Should().BeTrue();
            using var cold = this.Open();
            Ids(cold).Should().Equal(Enumerable.Range(1, Rows));
        }

        [Fact]
        public void A_write_that_waits_for_an_open_transaction_is_cut_off_before_that_one_ends()
        {
            _peer.BeginTrans();
            _peer.Insert("rows", Enumerable.Range(1000, 5).Select(id => Row(id, 5000)), BsonAutoId.Int32);
            var waiting = Task.Factory.StartNew(() => _peer.Insert("rows", new[] { Row(2000) }, BsonAutoId.Int32),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var monitor = _survivor.GetMonitor();
            SpinWait.SpinUntil(() => monitor.Transactions.Count == 2, Bound).Should().BeTrue();
            bool? cutOff = null;
            // The rollback; it still holds the collection.
            AtNextLogWrite(_peer, () => cutOff = monitor.Transactions.All(transaction => transaction.IsCutOff));

            OnAnotherThread(_peer.Dispose);

            cutOff.Should().BeTrue("the write goes on as soon as the collection is free");
            CutOff(() => waiting.GetAwaiter().GetResult());
            this.OnlyThePeerEnded();
        }

        [Fact]
        public void Closing_the_last_database_writes_nothing_for_an_open_transaction()
        {
            _survivor.Dispose();
            _peer.Pragma(Pragmas.CHECKPOINT, 0);
            _peer.Checkpoint();
            _peer.BeginTrans();
            _peer.Insert("rows", new[] { Row(1000, 5000), Row(1001, 5000) }, BsonAutoId.Int32);
            var writes = 0;
            ((EngineState)Field(_peer, "_state")).SimulateDiskWriteFail = _ => writes++;

            OnAnotherThread(_peer.Dispose);

            writes.Should().Be(0, "the next open finds the file without the transaction anyway");
            using var cold = this.Open();
            Ids(cold).Should().Equal(Enumerable.Range(1, Rows));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_cut_off_reader_can_be_disposed_with_documents_left(bool last)
        {
            if (last) _survivor.Dispose();
            _peer.EnsureIndex("rows", "group", "$.group", false);
            var reader = _peer.Query("rows", new Query { GroupBy = "$.group", Select = "{ key: @key, first: FIRST(*._id) }" });
            reader.Read().Should().BeTrue();

            OnAnotherThread(_peer.Dispose);

            reader.Invoking(r => r.Dispose()).Should().NotThrow("whoever closes a reader wants nothing from it");
            if (!last) this.OnlyThePeerEnded();
        }

#if TESTING
        [Fact]
        public void A_commit_starts_no_checkpoint_beside_the_close()
        {
            _survivor.Dispose();
            _peer.Pragma(Pragmas.CHECKPOINT, 1);
            _peer.Checkpoint();
            var caller = Thread.CurrentThread;
            var state = (EngineState)Field(_peer, "_state");
            using var closeCheckpoint = new ManualResetEventSlim();
            using var returned = new ManualResetEventSlim();
            var ofCaller = 0;
            state.CheckpointStage = _ =>
            {
                if (Thread.CurrentThread == caller) ofCaller++;
                else if (!closeCheckpoint.IsSet)
                {
                    closeCheckpoint.Set();
                    returned.Wait(Bound);
                }
            };
            Task closing = null;
            TransactionService.AfterCommitStateSet = _ =>
            {
                TransactionService.AfterCommitStateSet = null;
                closing = Task.Run(_peer.Dispose);
                closeCheckpoint.Wait(Bound).Should().BeTrue("the log is over its size");
            };
            try
            {
                _peer.Insert("rows", new[] { Row(1000, 5000), Row(1001, 5000) }, BsonAutoId.Int32).Should().Be(2);
            }
            finally
            {
                TransactionService.AfterCommitStateSet = null;
                returned.Set();
            }

            closing.Wait(Bound).Should().BeTrue();
            ofCaller.Should().Be(0);
            using var cold = this.Open();
            Ids(cold).Should().Equal(Enumerable.Range(1, Rows).Concat(new[] { 1000, 1001 }));
        }
#endif

        [Fact]
        public void A_reader_that_two_threads_close_is_released_once()
        {
            // The caller closes its reader while a Dispose on another thread ends the reader's transaction.
            var cache = ((DiskService)Field(_survivor, "_disk")).Cache;
            using var start = new Barrier(2);
            LiteEngine database = null;
            var disposer = Task.Factory.StartNew(() =>
            {
                for (var round = 0; round < 500; round++)
                {
                    start.SignalAndWait(Bound);
                    database.Dispose();
                    start.SignalAndWait(Bound);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            for (var round = 0; round < 500; round++)
            {
                database = this.Open();
                var reader = database.Query("rows", new Query());
                for (var i = 0; i < 100; i++) reader.Read();
                start.SignalAndWait(Bound);
                reader.Dispose();
                start.SignalAndWait(Bound);
                cache.PinnedPages.Should().Be(0);
                Locker.TransactionsCount.Should().Be(0);
            }
            disposer.Wait(Bound).Should().BeTrue();
            _peer.Dispose();
            this.OnlyThePeerEnded();
        }
    }
}
