#if NET8_0_OR_GREATER
using System;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;

namespace LiteDB.Internals
{
    /// <summary>
    /// Linger S3b tests: holds this process's ticker at its first evaluation of one idle
    /// participant until <see cref="Release"/>, so another process can move the content words
    /// before that participant is evaluated again, and counts its evaluations. A drain queued
    /// during evaluation n is recorded as n, so "1" means the first tick after the hold.
    /// Installs <see cref="SharedIdleTicker.TickerStage"/> and clears it on dispose.
    /// </summary>
    internal sealed class SharedLingerTickHold : IDisposable
    {
        private readonly SharedMemoryReaderTable _table;
        private readonly ManualResetEventSlim _reached = new ManualResetEventSlim(), _resume = new ManualResetEventSlim();
        private int _evaluations, _queuedAt = -1;

        internal SharedLingerTickHold(SharedMemoryReaderTable table)
        {
            _table = table;
            SharedIdleTicker.TickerStage = (stage, current) =>
            {
                if (!ReferenceEquals(current, _table)) return;
                if (stage == "evaluate" && Interlocked.Increment(ref _evaluations) == 1)
                {
                    _reached.Set();
                    _resume.Wait(TimeSpan.FromSeconds(30));
                }
                else if (stage == "queued") Interlocked.CompareExchange(ref _queuedAt, Volatile.Read(ref _evaluations), -1);
            };
            _reached.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the ticker evaluates an idle participant");
        }

        internal int Evaluations => Volatile.Read(ref _evaluations);

        /// <summary>The evaluation during which the drain was queued, or -1.</summary>
        internal int QueuedAt => Volatile.Read(ref _queuedAt);

        internal void Release() => _resume.Set();

        public void Dispose()
        {
            _resume.Set();
            SharedIdleTicker.TickerStage = null;
        }
    }
}
#endif
