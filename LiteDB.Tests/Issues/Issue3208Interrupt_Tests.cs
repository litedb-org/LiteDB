using System;
using System.Collections;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Thread.Interrupt makes the next lock that has to wait throw. In a finally or a close, what that lock
    /// protects would then never happen: a count stays up that Dispose waits for, or a file stays open.
    /// Each test interrupts a thread just before such a lock and lets another thread hold it.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class Issue3208Interrupt_Tests : IDisposable
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
        private readonly TempFile _file = new TempFile();
        private readonly TestEngines _engines = new TestEngines();

        public void Dispose()
        {
            _engines.Dispose();
            _file.Dispose();
        }

        [Fact]
        public void An_interrupted_open_does_not_keep_Dispose_waiting()
        {
            using (var seed = this.Open()) Insert(seed, 1);
            var engine = this.Open();
            var pool = Pool(engine, "_dataPool");
            var idle = (ConcurrentBag<Stream>)Field(pool, "_pool");
            while (idle.TryTake(out var stream)) stream.Dispose();
            var interrupted = false;
            pool.BeforeOpen = () =>
            {
                pool.BeforeOpen = null;
                HoldBriefly(Field(pool, "_openGate"));
                Thread.CurrentThread.Interrupt();
                interrupted = true;
            };

            Exception error = null;
            OnThread(() => error = Record.Exception(() => { using var reader = engine.Query("rows", new Query()); while (reader.Read()) { } }));

            interrupted.Should().BeTrue("otherwise this tests nothing, but the query reported {0}", error);
            ((int)Field(pool, "_opening")).Should().Be(0);
            OnThread(engine.Dispose);
        }

        [Fact]
        public void An_interrupted_close_still_closes_the_files()
        {
            var engine = this.Open();
            Insert(engine, 1);
            var pool = Pool(engine, "_logPool");
            var writer = pool.Writer.Value;
            Exception after = null;

            OnThread(() =>
            {
                HoldBriefly(Field(pool, "_openGate"));
                Thread.CurrentThread.Interrupt();
                pool.Dispose();
                after = Record.Exception(() => Thread.Sleep(1));
            });

            writer.CanWrite.Should().BeFalse("the pool counts as disposed, so nobody else closes it");
            after.Should().BeOfType<ThreadInterruptedException>("the caller gets its interrupt back");
            OnThread(engine.Dispose);
        }

        [Fact]
        public void An_interrupted_close_still_deletes_the_empty_log()
        {
            var engine = this.Open();
            Insert(engine, 1);
            engine.Checkpoint();
            var writer = Pool(engine, "_logPool").Writer.Value;

            OnThread(() =>
            {
                HoldBriefly(writer);
                Thread.CurrentThread.Interrupt();
                engine.Dispose();
            });

            File.Exists(FileHelper.GetLogFile(_file.Filename)).Should().BeFalse();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_interrupted_write_leaves_no_collection_locked(bool replaces)
        {
            using var engine = this.Open();
            Insert(engine, 1);
            using var other = this.Open();

            OnThread(() =>
            {
                engine.BeginTrans();
                var transaction = engine.GetMonitor().GetTransaction(true, false, out _);
                if (replaces) transaction.CreateSnapshot(LockMode.Read, "rows", false);
                HoldBriefly(Field(transaction, "_snapshots"));
                Thread.CurrentThread.Interrupt();
                Record.Exception(() => transaction.CreateSnapshot(LockMode.Write, "rows", false));
                Record.Exception(() => Thread.Sleep(1));
                engine.Rollback();
            });

            OnThread(() => Insert(other, 2));
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void An_interrupted_shared_write_does_not_keep_Dispose_waiting()
        {
            using var shared = new SharedEngine(new EngineSettings { Filename = _file.Filename });
            var acquiring = (IDictionary)Field(shared, "_acquiring");

            OnThread(() =>
            {
                var scope = (IDisposable)Method(shared, "EnterAcquiring").Invoke(shared, null);
                acquiring.Count.Should().Be(1);
                HoldBriefly(Field(shared, "_useLock"));
                Thread.CurrentThread.Interrupt();
                Record.Exception(scope.Dispose);
                Record.Exception(() => Thread.Sleep(1));
            });

            acquiring.Count.Should().Be(0);
        }
#endif

        /// <summary>Another thread owns the lock when this returns, and for a short time after.</summary>
        private static void HoldBriefly(object gate)
        {
            using var held = new ManualResetEventSlim();
            Task.Factory.StartNew(() =>
            {
                lock (gate)
                {
                    held.Set();
                    Thread.Sleep(200);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            held.Wait(Bound).Should().BeTrue();
        }

        private static void OnThread(Action action)
        {
            Exception error = null;
            var thread = new Thread(() => error = Record.Exception(action)) { IsBackground = true };
            thread.Start();
            thread.Join(Bound).Should().BeTrue("nothing may wait for ever");
            error.Should().BeNull();
        }

        private LiteEngine Open() => _engines.Open(new EngineSettings { Filename = _file.Filename });

        private static void Insert(LiteEngine engine, int id) =>
            engine.Insert("rows", new[] { new BsonDocument { ["_id"] = id } }, BsonAutoId.Int32);

        private static StreamPool Pool(LiteEngine engine, string name) => (StreamPool)Field(Field(engine, "_disk"), name);

        private static MethodInfo Method(object target, string name) =>
            target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);

        private static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    }
}
