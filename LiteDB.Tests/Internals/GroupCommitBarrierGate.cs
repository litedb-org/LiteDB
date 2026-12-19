#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;

namespace LiteDB.Tests.Internals
{
    /// <summary>Holds the first grouped device barrier and counts WAL index confirmations.</summary>
    internal sealed class GroupCommitBarrierGate : IDisposable
    {
        private readonly ManualResetEventSlim _held = new ManualResetEventSlim();
        private readonly ManualResetEventSlim _release = new ManualResetEventSlim();
        private int _confirmed, _barriers;

        public GroupCommitBarrierGate()
        {
            EngineState.SimulateProcessCrash = phase =>
            {
                if (phase == "wal-after-index-confirmation") Interlocked.Increment(ref _confirmed);
                if (phase != "wal-before-durable-flush" || Interlocked.Increment(ref _barriers) != 1) return;
                _held.Set();
                _release.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            };
        }

        public int ConfirmedCount => Volatile.Read(ref _confirmed);
        public int Barriers => Volatile.Read(ref _barriers);

        public void Held() => _held.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();

        public async Task Confirmed(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (this.ConfirmedCount < count && DateTime.UtcNow < deadline) await Task.Delay(5);
            this.ConfirmedCount.Should().Be(count);
        }

        public async Task ReleaseAndAwait(params Task<Exception>[] tasks)
        {
            _release.Set();
            try
            {
                foreach (var task in tasks.Where(x => x != null))
                {
                    (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20)))).Should().BeSameAs(task);
                    (await task).Should().BeNull();
                }
            }
            finally { EngineState.SimulateProcessCrash = null; }
        }

        public void Dispose()
        {
            _release.Set();
            EngineState.SimulateProcessCrash = null;
            _held.Dispose();
            _release.Dispose();
        }

        public static Task<Exception> Run(Action action) => Task.Factory.StartNew(() =>
        {
            try { action(); return null; }
            catch (Exception error) { return error; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
}
#endif
