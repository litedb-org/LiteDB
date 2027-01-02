using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Tests.InterruptedWait;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Threads that read, write, use handles, and open and dispose connections are interrupted all the time, at
    /// whatever they do. A call may fail with the interrupt and with nothing else, no thread waits for something
    /// an interrupted one left behind, and what was acknowledged is there after a cold open.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class InterruptStress_Tests : IDisposable
    {
        private static readonly TimeSpan Duration = TimeSpan.FromSeconds(4);
        private readonly TempFile _file = new TempFile();
        private readonly ConcurrentQueue<int> _acknowledged = new ConcurrentQueue<int>();
        private readonly ConcurrentQueue<Exception> _unexpected = new ConcurrentQueue<Exception>();
        private int _lastId;
        private int _interrupted;
        private volatile bool _stop;

        public void Dispose() => _file.Dispose();

        [Fact]
        public void Direct() => this.Run("Direct");

#if NET8_0_OR_GREATER
        [Fact]
        public void Shared_one_file() => this.Run("Shared");

        [Fact]
        public void Shared_two_files() => this.Run("Shared;Shared One File=false");
#endif

        private void Run(string connection)
        {
            LiteDatabase Open() => new LiteDatabase("Filename=" + _file.Filename + ";Connection=" + connection);
            var first = Open();
            var second = Open();
            first.GetCollection("a").Insert(Row(this.NextId()));
            var threads = new[]
            {
                this.Worker(() => Read(first, "a")),
                this.Worker(() => Read(second, "a")),
                this.Worker(() => this.Write(first, "a")),
                this.Worker(() => this.Write(second, "a")),
                this.Worker(() => this.Write(second, "b")),
                this.Worker(() => this.WriteInTransaction(first, "b")),
                this.Worker(() => this.WriteWithHandle(second, "a")),
                this.Worker(() =>
                {
                    LiteDatabase own = null;
                    try
                    {
                        own = Open();
                        this.Write(own, "a");
                    }
                    finally { own?.Dispose(); }
                })
            };
            foreach (var thread in threads) thread.Start();

            // On this thread: where Thread.Interrupt is not supported the test fails instead of testing nothing.
            var clock = Stopwatch.StartNew();
            var random = new Random(3218);
            try
            {
                while (clock.Elapsed < Duration)
                {
                    threads[random.Next(threads.Length)].Interrupt();
                    Thread.Sleep(1);
                }
            }
            catch
            {
                // Otherwise the threads go on writing beside the next tests of this process.
                _stop = true;
                foreach (var thread in threads) thread.Join(Bound);
                first.Dispose();
                second.Dispose();
                throw;
            }
            _stop = true;
            // Nobody is interrupted any more: a thread that still waits, waits for something left behind.
            foreach (var thread in threads) thread.Join(Bound).Should().BeTrue("nothing may wait for ever");
            string.Join(Environment.NewLine, _unexpected).Should().BeEmpty("a call may fail with the interrupt and with nothing else");
            _interrupted.Should().BeGreaterThan(0);

            // A lock, a lease, a pin or a mutex that stayed behind would stop one of these.
            OnThread(() => this.Write(first, "a"));
            OnThread(() => this.Write(second, "b"));
            OnThread(() => { using var third = Open(); this.Write(third, "a"); });
            if (connection == "Direct")
            {
                var engine = (LiteEngine)Field(first, "_engine");
                ((LockService)Field(engine, "_locker")).TransactionsCount.Should().Be(0);
                engine.GetWalIndex().SnapshotCount.Should().Be(0);
                engine.GetMonitor().Transactions.Count.Should().Be(0);
                ((DiskService)Field(engine, "_disk")).Cache.LoadingPages.Should().Be(0);
            }
            OnThread(first.Dispose);
            OnThread(second.Dispose);

            using var cold = new LiteDatabase(_file.Filename);
            var present = new HashSet<int>(new[] { "a", "b" }.SelectMany(name => cold.GetCollection(name).FindAll()).Select(row => row["_id"].AsInt32));
            _acknowledged.Where(id => !present.Contains(id)).Should().BeEmpty("an acknowledged write must survive");
        }

        private Thread Worker(Action call) => new Thread(() =>
        {
            while (!_stop)
            {
                try { call(); }
                catch (ThreadInterruptedException) { Interlocked.Increment(ref _interrupted); }
                catch (Exception error) { _unexpected.Enqueue(error); return; }
            }
        }) { IsBackground = true };

        private static void Read(LiteDatabase db, string collection)
        {
            foreach (var _ in db.GetCollection(collection).Find(Query.All(Query.Descending), limit: 5)) { }
        }

        private void Write(LiteDatabase db, string collection)
        {
            var id = this.NextId();
            db.GetCollection(collection).Insert(Row(id));
            _acknowledged.Enqueue(id);
        }

        private void WriteInTransaction(LiteDatabase db, string collection)
        {
            var id = this.NextId();
            var committed = false;
            db.BeginTrans();
            try
            {
                db.GetCollection(collection).Insert(Row(id));
                committed = db.Commit();
            }
            finally { if (!committed) db.Rollback(); }
            _acknowledged.Enqueue(id);
        }

        private void WriteWithHandle(LiteDatabase db, string collection)
        {
            var id = this.NextId();
            using (var transaction = db.BeginTransaction())
            {
                transaction.GetCollection(collection).Insert(Row(id));
                transaction.Commit();
            }
            _acknowledged.Enqueue(id);
        }

        private int NextId() => Interlocked.Increment(ref _lastId);

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["v"] = new string('v', id % 300) };
    }
}
