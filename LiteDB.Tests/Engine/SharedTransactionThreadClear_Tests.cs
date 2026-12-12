using System;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Lease-file: another thread disposes the owner's mutex-retaining result, and its close
    /// forgets the thread of the ended transaction while the owner begins a new one. The forget
    /// must not clear the thread the new transaction has just published; else the owner's next
    /// call takes its own live transaction for an exited owner's: its work is discarded, "owner
    /// thread exited" is thrown, and its mutex recursion stays held until the thread exits. The
    /// "ended-transaction-thread" stage pauses the forget between its check and its write.
    /// </summary>
    [Collection(nameof(SharedAbandonedReaderCollection))]
    public class SharedTransactionThreadClear_Tests
    {
        [Fact]
        public void Forgetting_an_ended_transaction_thread_never_clears_a_new_owner()
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file.Filename);
            var settings = new EngineSettings { Filename = file.Filename, SharedOneFile = false };
            var engine = new SharedEngine(settings);
            using var paused = new ManualResetEventSlim();
            using var begun = new ManualResetEventSlim();
            Thread disposer = null;
            Exception disposeError = null;
            try
            {
                // A result of an ended explicit transaction keeps the owner's mutex recursion.
                engine.BeginTrans().Should().BeTrue();
                var reader = engine.Query("docs", new Query());
                reader.Should().BeOfType<SharedDataReader>("the result must stream beyond the buffering budget");
                reader.Read().Should().BeTrue();
                engine.Rollback().Should().BeTrue();

                var fired = 0;
                engine.OwnershipStage = stage =>
                {
                    if (stage != "ended-transaction-thread" || !ReferenceEquals(Thread.CurrentThread, disposer) ||
                        Interlocked.Exchange(ref fired, 1) != 0) return;
                    paused.Set();
                    // Give the owner's BeginTrans every chance to publish inside this window.
                    begun.Wait(TimeSpan.FromSeconds(1));
                };
                disposer = new Thread(() => disposeError = Record.Exception(() => reader.Dispose())) { IsBackground = true };
                disposer.Start();
                paused.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the result's close must forget the ended transaction's thread");

                engine.BeginTrans().Should().BeTrue();
                begun.Set();
                disposer.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
                disposeError.Should().BeNull();
                engine.OwnershipStage = null;

                // The owner is alive and owns its new transaction.
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                engine.Commit().Should().BeTrue();
                engine.MutexOwner.IsHeld.Should().BeFalse("the committed transaction returned its recursion");

                using var peer = new SharedEngine(settings.Clone());
                Exception peerError = null;
                var write = new Thread(() => peerError = Record.Exception(() =>
                    peer.Insert("peer", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32))) { IsBackground = true };
                write.Start();
                write.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
                peerError.Should().BeNull();
            }
            finally
            {
                engine.OwnershipStage = null;
                begun.Set();
                disposer?.Join(TimeSpan.FromSeconds(10));
                engine.Dispose();
            }
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("other").Count().Should().Be(1);
            db.GetCollection("peer").Count().Should().Be(1);
        }
    }
}
