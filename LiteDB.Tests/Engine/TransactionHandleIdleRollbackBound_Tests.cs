using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// AS2-INPROC-03: database Dispose must keep its bound (D-10) even when settling an idle
    /// handle blocks. Here the idle handle's rollback waits for the header, which another
    /// handle's commit holds while it is blocked inside the caller-supplied log stream.
    /// </summary>
    public class TransactionHandleIdleRollbackBound_Tests
    {
        private static readonly TimeSpan Bound = TransactionHandles.CloseCallWait;

        [Fact]
        public void Dispose_keeps_its_bound_when_an_idle_handle_rollback_waits_for_a_blocked_commit()
        {
            using var events = new OverdueEvents();
            using var log = new BlockingLogStream();
            using var data = new MemoryStream();
            var db = new LiteDatabase(data, logStream: log);
            var committing = db.BeginTransaction();
            committing.GetCollection("a").Insert(new BsonDocument { ["_id"] = 1, ["v"] = new string('a', 20000) });
            var idle = db.BeginTransaction();
            idle.GetCollection("b").Insert(new BsonDocument { ["_id"] = 1, ["v"] = new string('b', 20000) });
            log.Armed = true;
            var commit = Task.Factory.StartNew(committing.Commit, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task<TimeSpan> close = null;
            try
            {
                log.Entered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the commit must block inside the log write");
                close = Task.Factory.StartNew(() =>
                {
                    var clock = Stopwatch.StartNew();
                    db.Dispose();
                    return clock.Elapsed;
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                close.Wait(Bound + TimeSpan.FromSeconds(5)).Should().BeTrue("Dispose is bounded while the idle rollback waits");
                close.Result.Should().BeGreaterThanOrEqualTo(Bound - TimeSpan.FromMilliseconds(50), "Dispose waits its bound first");
                events.Count.Should().Be(1, "the overdue close is reported once, by event 5");
                commit.IsCompleted.Should().BeFalse("the blocked commit was not abandoned");
            }
            finally
            {
                log.Release.Set();
                commit.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                close?.Wait(TimeSpan.FromSeconds(30));
            }

            SpinWait.SpinUntil(() => idle.State == LiteTransactionState.RolledBack, TimeSpan.FromSeconds(30))
                .Should().BeTrue("the close owner rolls the idle handle back once the header is free");
            committing.State.Should().Be(LiteTransactionState.Committed);
            db.Dispose();
        }

        private sealed class BlockingLogStream : MemoryStream
        {
            public volatile bool Armed;
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim Release = new ManualResetEventSlim(false);

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (Armed)
                {
                    Armed = false;
                    Entered.Set();
                    if (!Release.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException();
                }
                base.Write(buffer, offset, count);
            }
        }

        // Counts DisposeHandleCallOverdue (id 5) events of the LiteDB.Shared source.
        private sealed class OverdueEvents : EventListener
        {
            private int _count;
            internal int Count => Volatile.Read(ref _count);
            protected override void OnEventSourceCreated(EventSource source)
            {
                if (source.Name == "LiteDB.Shared") EnableEvents(source, EventLevel.Verbose);
            }
            protected override void OnEventWritten(EventWrittenEventArgs e)
            {
                if (e.EventId == 5) Interlocked.Increment(ref _count);
            }
        }
    }
}
