using System;
using System.Collections.Generic;
using System.IO;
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
    /// Disposing one of several databases of a file while its calls run ends only those calls. Each test forces
    /// the order that one in a few dozen random runs had: a lease returned twice, taking another reader's, or
    /// pages released under a running call, whose failed assertion stopped the host and marked the file damaged.
    /// </summary>
    [Collection("DirectProcessHost")]
    public partial class Issue3208_Tests : IDisposable
    {
        private const int Rows = 500;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
        private readonly TempFile _file = new TempFile();
        private readonly LiteEngine _survivor;
        private readonly LiteEngine _peer;

        public Issue3208_Tests()
        {
            _survivor = this.Open();
            _survivor.Insert("rows", Enumerable.Range(1, Rows).Select(id => Row(id, 200)), BsonAutoId.Int32);
            _survivor.Checkpoint(); // later reads come from the file
            _peer = this.Open();
        }

        public void Dispose()
        {
            _peer.Dispose();
            _survivor.Dispose();
            _file.Dispose();
        }

        [Theory]
        [InlineData("query")]
        [InlineData("begin")]
        [InlineData("insert")]
        public void A_registration_that_a_dispose_overtakes_returns_its_own_lease_only(string call)
        {
            // Ordinary leases are counted per thread, for all databases of the file.
            using var reader = _survivor.Query("rows", new Query());
            reader.Read().Should().BeTrue();
            var registry = (TransactionRegistry)Field(_peer.GetMonitor(), "_transactions");
            registry.RegistrationStage = stage =>
            {
                if (stage != "published") return;
                registry.RegistrationStage = null;
                OnAnotherThread(_peer.Dispose);
            };

            var ended = Record.Exception(() =>
            {
                if (call == "query") _peer.Query("rows", new Query()).Dispose();
                if (call == "begin") _peer.BeginTrans();
                if (call == "insert") _peer.Insert("rows", new[] { Row(9999) }, BsonAutoId.Int32);
            });

            Locker.TransactionsCount.Should().Be(1, "the open reader has its lease");
            OnAnotherThread(() => Locker.TryEnterExclusive(out _).Should().BeFalse("a reader is open"));
            var read = 1;
            while (reader.Read()) read++;
            read.Should().Be(Rows);
            reader.Dispose();
            CutOff(() => throw ended);
            this.OnlyThePeerEnded();
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void A_query_that_a_dispose_overtakes_ends_alone(bool whileReading, bool sameThread)
        {
            var read = 0;
            CutOff(() =>
            {
                if (!whileReading) this.AtNextPageRead(() => this.DisposePeer(sameThread));
                using var reader = _peer.Query("rows", new Query());
                if (whileReading) this.AtNextPageRead(() => this.DisposePeer(sameThread));
                while (reader.Read()) read++;
            });

            read.Should().BeLessThan(Rows);
            this.OnlyThePeerEnded();
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void A_write_that_a_dispose_overtakes_is_rolled_back(bool transaction, bool sameThread)
        {
            IEnumerable<BsonDocument> Documents()
            {
                for (var id = 1000; id < 1050; id++)
                {
                    if (id == 1040) this.DisposePeer(sameThread);
                    yield return Row(id, 5000); // reaches the page limit: some pages are in the log already
                }
            }

            CutOff(() =>
            {
                if (transaction) _peer.BeginTrans();
                _peer.Insert("rows", Documents(), BsonAutoId.Int32);
            });

            this.OnlyThePeerEnded();
        }

        [Fact]
        public void A_transaction_between_two_calls_is_rolled_back_by_a_dispose_on_another_thread()
        {
            _peer.BeginTrans().Should().BeTrue();
            _peer.Insert("rows", Enumerable.Range(1000, 50).Select(id => Row(id, 5000)), BsonAutoId.Int32);

            OnAnotherThread(_peer.Dispose);

            // The thread is free for the other database, and its old transaction is gone.
            _survivor.BeginTrans().Should().BeTrue();
            _survivor.Rollback().Should().BeTrue();
            CutOff(() => _peer.Commit());
            this.OnlyThePeerEnded();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_reader_between_two_documents_is_ended_by_a_dispose_on_another_thread(bool grouped)
        {
            var query = new Query();
            if (grouped)
            {
                query.GroupBy = "$.group";
                query.Select = "{ group: @key, first: FIRST(*._id) }";
            }
            var reader = _peer.Query("rows", query);
            reader.Read().Should().BeTrue();

            OnAnotherThread(_peer.Dispose);

            Locker.TransactionsCount.Should().Be(0, "nobody is reading");
            CutOff(() => reader.Read());
            reader.Dispose();
            this.OnlyThePeerEnded();

            using var second = this.Open();
            var abandoned = second.Query("rows", query);
            abandoned.Read().Should().BeTrue();
            OnAnotherThread(second.Dispose);
            abandoned.Invoking(r => r.Dispose()).Should().NotThrow("the caller only closes its reader");
            this.OnlyThePeerEnded();
        }

        [Fact]
        public void A_commit_that_has_begun_wins_over_a_dispose()
        {
            AtNextLogWrite(_peer, () => OnAnotherThread(_peer.Dispose));

            _peer.Insert("rows", new[] { Row(1000) }, BsonAutoId.Int32).Should().Be(1);

            this.OnlyThePeerEnded(1000);
        }

        [Fact]
        public void A_failed_rollback_of_a_cut_off_transaction_stops_the_host()
        {
            // As for every other failed rollback: nothing may be written after it.
            _peer.BeginTrans();
            _peer.Insert("rows", Enumerable.Range(1000, 5).Select(id => Row(id, 5000)), BsonAutoId.Int32);
            var reader = _peer.Query("rows", new Query());
            this.AtNextPageRead(() =>
            {
                OnAnotherThread(_peer.Dispose);
                AtNextLogWrite(_peer, () => throw new IOException("injected"));
            });

            reader.Invoking(r => { while (r.Read()) { } }).Should().Throw<IOException>().WithMessage("injected");

            _survivor.Invoking(e => e.Query("rows", new Query())).Should().Throw<IOException>().WithMessage("*injected*");
            _survivor.Dispose();
            using var cold = this.Open();
            Ids(cold).Should().Equal(Enumerable.Range(1, Rows));
        }

        [Fact]
        public void Closing_the_last_database_ends_its_running_query_and_releases_the_file()
        {
            _survivor.Dispose();
            var cache = ((DiskService)Field(_peer, "_disk")).Cache;
            Exception released = null;

            CutOff(() =>
            {
                using var reader = _peer.Query("rows", new Query());
                this.AtNextPageRead(() =>
                {
                    OnAnotherThread(_peer.Dispose);
                    try { using (new FileStream(_file.Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } }
                    catch (Exception ex) { released = ex; }
                });
                while (reader.Read()) { }
            });

            released.Should().BeNull("Dispose has returned, so the file is free");
            cache.TotalPages.Should().Be(0, "the call that ended last releases the memory");
            Locker.TransactionsCount.Should().Be(0);
            this.FileIsSound();
        }

        [Theory]
        [InlineData(false, 1000)]
        [InlineData(true, 1000)]
        [InlineData(false, 0)] // no close checkpoint, which would wait for the batch itself
        [InlineData(true, 0)]
        public void Closing_the_last_database_keeps_a_commit_that_it_acknowledges(bool durable, int checkpoint)
        {
            _peer.Dispose();
            _survivor.Pragma(Pragmas.CHECKPOINT, checkpoint);
            _survivor.Checkpoint();
            _survivor.Dispose();
            using var engine = new LiteEngine(new EngineSettings { Filename = _file.Filename, DurableCommits = durable });
            Task closing = null;
            // The log is still empty here, and a close deletes an empty log.
            AtNextLogWrite(engine, () =>
            {
                closing = Task.Run(engine.Dispose);
                closing.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("it waits for the batch before it looks");
            });

            Exception refused = null;
            try { engine.Insert("rows", new[] { Row(1000) }, BsonAutoId.Int32).Should().Be(1); }
            catch (LiteException ex) when (ex.Message.Contains("while a commit was running")) { refused = ex; }

            closing.Wait(Bound).Should().BeTrue();
            // A durable commit can find the engine closed before its sync. It then does not know the outcome.
            if (!durable) refused.Should().BeNull();
            using var cold = this.Open();
            if (refused == null) Ids(cold).Should().Contain(1000);
            Ids(cold).Where(id => id <= Rows).Should().HaveCount(Rows);
        }

        [Fact]
        public void Closing_a_database_does_not_wait_for_a_lock_of_its_own_ordinary_transaction()
        {
            // The handle's call waits for the collection, which this thread can no longer release: the closing
            // database refuses its Commit and Rollback. That lasted until the lock timeout of a minute, for
            // every database of the file.
            using var database = new LiteDatabase(this.Open());
            database.BeginTrans().Should().BeTrue();
            database.GetCollection("rows").Insert(Row(1000));
            var waiting = Task.Run(() =>
            {
                using var transaction = database.BeginTransaction();
                transaction.GetCollection("rows").Insert(Row(1001));
            });
            waiting.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("the collection is locked");

            OnAnotherThread(database.Dispose);

            waiting.Wait(Bound).Should().BeTrue("the collection was free as soon as the database closed");
            _peer.Dispose();
            this.OnlyThePeerEnded();
        }

        [Fact]
        public void A_transaction_inside_an_exclusive_operation_returns_no_lease()
        {
            // It is admitted by the operation, without a lease of its own.
            var monitor = _peer.GetMonitor();
            Locker.EnterExclusive().Should().BeTrue();
            var inside = monitor.GetTransaction(true, true, out _);
            Locker.TransactionsCount.Should().Be(0);
            Locker.ExitExclusive();
            using var reader = _survivor.Query("rows", new Query());

            monitor.ReleaseTransaction(inside);

            Locker.TransactionsCount.Should().Be(1, "the reader's lease is not the transaction's");
        }

        /// <summary>The other databases go on, nothing of the peer is left, and the file was not marked as damaged.</summary>
        private void OnlyThePeerEnded(params int[] added)
        {
            Locker.TransactionsCount.Should().Be(0);
            _survivor.GetMonitor().Transactions.Should().BeEmpty();
            ((DiskService)Field(_survivor, "_disk")).Cache.PinnedPages.Should().Be(0);
            ((DiskService)Field(_survivor, "_disk")).Cache.WritablePages.Should().Be(0);
            CutOff(() => _peer.Query("rows", new Query()));

            // Also from this thread, which made the peer's call, and in the same collection.
            var expected = Enumerable.Range(1, Rows).Concat(added).ToList();
            Ids(_survivor).Should().Equal(expected);
            using (var third = this.Open()) OnAnotherThread(() => third.Insert("rows", new[] { Row(2000) }, BsonAutoId.Int32));
            _survivor.Delete("rows", new BsonValue[] { 2000 }).Should().Be(1);
            _survivor.Checkpoint();
            Ids(_survivor).Should().Equal(expected);
            this.FileIsSound(added);
        }

        private void FileIsSound(params int[] added)
        {
            File.Copy(_file.Filename, _file.Filename + ".copy", true);
            try
            {
                using (var copy = new FileStream(_file.Filename + ".copy", FileMode.Open))
                {
                    copy.Position = HeaderPage.P_INVALID_DATAFILE_STATE;
                    copy.ReadByte().Should().Be(0, "the file is not damaged");
                }
                if (!((EngineState)Field(_survivor, "_state")).Disposed) return;
                using var cold = this.Open();
                Ids(cold).Should().Equal(Enumerable.Range(1, Rows).Concat(added));
            }
            finally
            {
                File.Delete(_file.Filename + ".copy");
            }
        }

        private void DisposePeer(bool sameThread)
        {
            if (sameThread) _peer.Dispose();
            else OnAnotherThread(_peer.Dispose);
        }

        private void AtNextPageRead(Action action)
        {
            var thread = Thread.CurrentThread;
            var state = (EngineState)Field(_peer, "_state");
            state.BeforePageRead = (_, __) =>
            {
                if (Thread.CurrentThread != thread) return;
                state.BeforePageRead = null;
                action();
            };
        }

        private static void AtNextLogWrite(LiteEngine engine, Action action)
        {
            var state = (EngineState)Field(engine, "_state");
            state.SimulateDiskWriteFail = _ =>
            {
                state.SimulateDiskWriteFail = null;
                action();
            };
        }

        private static void CutOff(Action call) =>
            call.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);

        private static void OnAnotherThread(Action action)
        {
            var task = Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            task.Wait(Bound).Should().BeTrue("nothing here may wait for the call that is paused");
        }

        private LockService Locker => (LockService)Field(_survivor, "_locker");

        private LiteEngine Open() => new LiteEngine(new EngineSettings { Filename = _file.Filename, TransactionPageLimit = 10 });

        private static BsonDocument Row(int id, int length = 10) =>
            new BsonDocument { ["_id"] = id, ["group"] = id / 100, ["payload"] = new string('x', length) };

        private static List<int> Ids(LiteEngine engine)
        {
            var ids = new List<int>();
            using var reader = engine.Query("rows", new Query());
            while (reader.Read()) ids.Add(reader.Current["_id"].AsInt32);
            return ids;
        }

        private static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    }
}
