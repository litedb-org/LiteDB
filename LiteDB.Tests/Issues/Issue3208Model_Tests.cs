using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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
    /// Several databases of one file in one process, with readers, writers, explicit transactions, handles and
    /// maintenance on them, while other threads keep disposing and reopening them. A model says what must hold:
    /// no exclusive access beside a reader the model knows, no lease left at the end, every acknowledged batch
    /// saved, every other batch absent, and nobody disturbed whose own database was not disposed.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class Issue3208Model_Tests
    {
        private const int Batch = 20;
        private static readonly TimeSpan Duration = TimeSpan.FromSeconds(3);
        // A slow machine can need longer until every situation that the test is about has occurred (#3301).
        private static readonly TimeSpan Longest = TimeSpan.FromSeconds(90);
        // Far below the lock timeout of a minute: nobody waits for a transaction that nobody can complete.
        private static readonly TimeSpan Quick = TimeSpan.FromSeconds(30);

        private readonly TempFile _file = new TempFile();
        private readonly ConcurrentQueue<string> _wrong = new ConcurrentQueue<string>();
        private readonly ConcurrentDictionary<int, bool> _acknowledged = new ConcurrentDictionary<int, bool>();
        private readonly ConcurrentDictionary<int, bool> _uncertain = new ConcurrentDictionary<int, bool>();
        private readonly ConcurrentDictionary<LiteDatabase, bool> _closed = new ConcurrentDictionary<LiteDatabase, bool>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _nextBatch, _knownReaders, _exclusive, _disposals, _cutOff;
        // The last database closes again and again, and only the documented errors are accepted.
        private bool _lastCloses;

        // Whether every count that the test asserts at its end is positive.
        private Func<bool> _allMet;

        private bool Running => _wrong.IsEmpty && (_clock.Elapsed < Duration || _clock.Elapsed < Longest && !_allMet());

        [Theory]
        [InlineData(false, true)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        public void Disposals_end_only_their_own_calls(bool shared, bool survivor)
        {
            using var file = _file;
            _allMet = () => Volatile.Read(ref _disposals) > 0 && Volatile.Read(ref _cutOff) > 0 &&
                (!survivor || shared || Volatile.Read(ref _exclusive) > 0);
            // Test builds count a page that is collected while in use, instead of ending the process.
            var leaked = 0;
#if DEBUG || TESTING
            PageBuffer.FinalizedInUse = _ => Interlocked.Increment(ref leaked);
#endif
            try
            {
                using (var seed = this.Open(shared)) seed.GetCollection("rows").Insert(Rows(-1000, 1000));
                var stays = survivor ? this.Open(shared) : null;
                var databases = Enumerable.Range(0, 3).Select(_ => this.Open(shared)).ToArray();
                var tasks = new List<Task>();
                for (var seed = 1; seed <= 6; seed++) tasks.Add(this.Start(seed, random => this.Work(databases, random)));
                for (var seed = 7; seed <= 8; seed++) tasks.Add(this.Start(seed, random => this.Replace(databases, shared, random)));
                if (survivor)
                {
                    for (var seed = 9; seed <= 10; seed++) tasks.Add(this.Start(seed, _ => this.ReadUndisturbed(stays)));
                    tasks.Add(this.Start(11, random => this.WriteUndisturbed(stays, random)));
                    if (!shared) tasks.Add(this.Start(12, _ => this.TakeExclusive(stays)));
                }

                Task.WaitAll(tasks.ToArray(), TimeSpan.FromMinutes(2)).Should().BeTrue("no call may wait forever");

                foreach (var database in databases) database.Dispose();
                if (survivor && !shared && _wrong.IsEmpty) NothingIsLeft(stays);
                stays?.Dispose();
                _wrong.Should().BeEmpty();
                _disposals.Should().BePositive();
                _cutOff.Should().BePositive("some disposals must have met a running call");
                if (survivor && !shared) _exclusive.Should().BePositive();
                using (var cold = this.Open(shared)) this.OnlyAcknowledgedBatchesAreSaved(cold);
            }
            finally
            {
#if DEBUG || TESTING
                GC.Collect();
                GC.WaitForPendingFinalizers();
                PageBuffer.FinalizedInUse = null;
#endif
            }
            leaked.Should().Be(0, "every page was released by the last user of its transaction");
        }

        /// <summary>
        /// The same without a database that keeps the file open, and with automatic checkpoints after every few
        /// commits: the files go under running calls, also under the checkpoint of a commit that is saved.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void Closing_the_last_database_ends_only_the_calls_and_says_so(int count)
        {
            using var file = _file;
            _lastCloses = true;
            _allMet = () => Volatile.Read(ref _cutOff) > 0;
            using (var seed = this.Open(false))
            {
                seed.CheckpointSize = 20;
                seed.GetCollection("rows").Insert(Rows(-1000, 1000));
            }
            var databases = Enumerable.Range(0, count).Select(_ => this.Open(false)).ToArray();
            var tasks = new List<Task>();
            for (var seed = 1; seed <= 6; seed++) tasks.Add(this.Start(seed, random => this.Work(databases, random)));
            for (var index = 0; index < count; index++)
            {
                var own = index;
                tasks.Add(this.Start(7 + index, random => this.Reopen(databases, own, random)));
            }

            Task.WaitAll(tasks.ToArray(), TimeSpan.FromMinutes(2)).Should().BeTrue("no call may wait forever");

            foreach (var database in databases) database.Dispose();
            _wrong.Should().BeEmpty();
            _cutOff.Should().BePositive("some disposals must have met a running call");
            using (var cold = this.Open(false)) this.OnlyAcknowledgedBatchesAreSaved(cold);
        }

        private void Work(LiteDatabase[] databases, Random random)
        {
            var database = Volatile.Read(ref databases[random.Next(databases.Length)]);
            var rows = database.GetCollection("rows");
            int batch = 0, kind = 0;
            try
            {
                kind = random.Next(6);
                switch (kind)
                {
                    case 0:
                        rows.FindById(-1 - random.Next(1000));
                        break;
                    case 1:
                        var read = rows.Query().Where("_id < 0").ToEnumerable().Count();
                        if (read != 1000) _wrong.Enqueue($"a query returned {read} of 1000 documents");
                        break;
                    case 2:
                        batch = this.NextBatch();
                        rows.Insert(Rows(batch * Batch, Batch));
                        _acknowledged[batch] = true;
                        break;
                    case 3:
                        batch = this.NextBatch();
                        database.BeginTrans();
                        foreach (var row in Rows(batch * Batch, Batch)) rows.Insert(row);
                        if (random.Next(4) == 0)
                        {
                            // "false": a Dispose has overtaken the rollback and is still ending the transaction.
                            if (!database.Rollback()) this.WaitForDispose(database);
                        }
                        else if (database.Commit()) _acknowledged[batch] = true;
                        else _wrong.Enqueue("an open transaction could not be committed");
                        break;
                    case 4:
                        batch = this.NextBatch();
                        using (var transaction = database.BeginTransaction())
                        {
                            transaction.GetCollection("rows").Insert(Rows(batch * Batch, Batch));
                            transaction.Commit();
                        }
                        _acknowledged[batch] = true;
                        break;
                    case 5:
                        // left open for the disposal, or abandoned to the next one on this thread
                        using (var reader = rows.Query().ExecuteReader())
                            for (var i = random.Next(200); i > 0 && reader.Read(); i--) { }
                        break;
                }
            }
            catch (Exception ex)
            {
                if (_lastCloses ? IsDocumented(ex, batch, handle: kind == 4) : IsDisposal(ex)) Interlocked.Increment(ref _cutOff);
                else _wrong.Enqueue("a call on a disposed database: " + ex);
                // Its commit had begun when the last database closed; the message says that the outcome is unknown.
                if (ex is System.IO.IOException || ex.Message.Contains("while a commit was running")) _uncertain[batch] = true;
                if (kind == 3) this.WaitForDispose(database);
            }
        }

        /// <summary>
        /// An open explicit transaction of this thread goes with its database: until that Dispose has returned, the
        /// other databases may refuse this thread. Afterwards none may.
        /// </summary>
        private void WaitForDispose(LiteDatabase database)
        {
            if (!SpinWait.SpinUntil(() => _closed.ContainsKey(database), Quick)) _wrong.Enqueue("Dispose did not return");
        }

        private void Replace(LiteDatabase[] databases, bool shared, Random random)
        {
            Thread.SpinWait(random.Next(20000));
            var index = random.Next(databases.Length);
            var next = this.Open(shared);
            this.Close(Interlocked.Exchange(ref databases[index], next));
        }

        private void Close(LiteDatabase old)
        {
            var clock = Stopwatch.StartNew();
            old.Dispose();
            if (clock.Elapsed > Quick) _wrong.Enqueue($"Dispose took {clock.Elapsed}");
            _closed[old] = true;
            Interlocked.Increment(ref _disposals);
        }

        private void Reopen(LiteDatabase[] databases, int index, Random random)
        {
            Thread.SpinWait(random.Next(400000));
            this.Close(databases[index]);
            Volatile.Write(ref databases[index], this.Open(false));
        }

        private void ReadUndisturbed(LiteDatabase database)
        {
            using (var reader = database.GetCollection("rows").Query().Where("_id < 0").ExecuteReader())
            {
                // Counted only while its lease is certainly held: from the first document to the last one.
                // The Read that finds no more returns the lease before it answers.
                var read = 0;
                while (reader.Read())
                {
                    read++;
                    if (read == 1) Interlocked.Increment(ref _knownReaders);
                    if (read == 1000) Interlocked.Decrement(ref _knownReaders);
                }
                if (read != 1000) _wrong.Enqueue($"an undisturbed reader saw {read} of 1000 documents");
            }
        }

        private void WriteUndisturbed(LiteDatabase database, Random random)
        {
            var batch = this.NextBatch();
            database.GetCollection("rows").Insert(Rows(batch * Batch, Batch));
            _acknowledged[batch] = true;
            Thread.SpinWait(random.Next(20000));
        }

        private void TakeExclusive(LiteDatabase database)
        {
            var locker = (LockService)Field(Engine(database), "_locker");
            if (locker.TransactionsCount < 0) _wrong.Enqueue("more leases returned than taken");
            if (!locker.TryEnterExclusive(out var exit, waitForReaders: true, milliseconds: 20)) return;
            try
            {
                Interlocked.Increment(ref _exclusive);
                var readers = Volatile.Read(ref _knownReaders);
                if (readers != 0) _wrong.Enqueue($"exclusive access beside {readers} readers");
            }
            finally
            {
                if (exit) locker.ExitExclusive();
            }
            Thread.Sleep(1);
        }

        private static void NothingIsLeft(LiteDatabase database)
        {
            var engine = Engine(database);
            var registry = (TransactionRegistry)Field(engine.GetMonitor(), "_transactions");
            registry.Snapshot().Should().BeEmpty();
            ((int)Field(registry, "_count")).Should().Be(0);
            ((LockService)Field(engine, "_locker")).TransactionsCount.Should().Be(0, "no operation is running");
            var cache = ((DiskService)Field(engine, "_disk")).Cache;
            cache.PinnedPages.Should().Be(0);
            cache.WritablePages.Should().Be(0);
        }

        private void OnlyAcknowledgedBatchesAreSaved(LiteDatabase database)
        {
            var saved = database.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).Where(id => id >= 0)
                .GroupBy(id => id / Batch).ToDictionary(group => group.Key, group => group.Count());
            _acknowledged.Keys.Where(batch => !saved.ContainsKey(batch)).Should().BeEmpty("a commit was acknowledged");
            saved.Where(batch => batch.Value != Batch).Should().BeEmpty("a batch is saved as a whole or not at all");
            saved.Keys.Where(batch => !_acknowledged.ContainsKey(batch) && !_uncertain.ContainsKey(batch))
                .Should().BeEmpty("a batch that was cut off is rolled back");
        }

        private int NextBatch() => Interlocked.Increment(ref _nextBatch);

        private static bool IsDisposal(Exception ex) => ex is ObjectDisposedException ||
            ex is LiteException { ErrorCode: LiteException.ENGINE_DISPOSED } ||
            ex is System.IO.IOException && ex.InnerException != null && IsDisposal(ex.InnerException);

        /// <summary>
        /// 137, or the IOException of a commit that did not reach the disk before the close. A transaction
        /// handle refuses a call after the close itself, as a disposed object.
        /// </summary>
        private static bool IsDocumented(Exception ex, int batch, bool handle) =>
            ex is LiteException { ErrorCode: LiteException.ENGINE_DISPOSED } || ex is System.IO.IOException && batch != 0 ||
            handle && ex is ObjectDisposedException { ObjectName: nameof(LiteDatabase) or nameof(ILiteTransaction) };

        private Task Start(int seed, Action<Random> step) => Task.Factory.StartNew(() =>
        {
            var random = new Random(seed);
            try { while (this.Running) step(random); }
            catch (Exception ex) { _wrong.Enqueue($"worker {seed}: {ex}"); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private LiteDatabase Open(bool shared) => new LiteDatabase(new ConnectionString
        {
            Filename = _file.Filename, Connection = shared ? ConnectionType.Shared : ConnectionType.Direct
        });

        private static IEnumerable<BsonDocument> Rows(int first, int count) => Enumerable.Range(first, count)
            .Select(id => new BsonDocument { ["_id"] = id, ["payload"] = new string('x', 300) });

        private static LiteEngine Engine(LiteDatabase database) => (LiteEngine)Field(database, "_engine");

        private static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    }
}
