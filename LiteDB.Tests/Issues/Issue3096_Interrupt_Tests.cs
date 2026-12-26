using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    [CollectionDefinition(nameof(Issue3096InterruptCollection), DisableParallelization = true)]
    public sealed class Issue3096InterruptCollection
    {
    }

    /// <summary>
    /// A Dispose that goes on after a failed step still waits for the calls it found running, gives the database
    /// free for other connections, and loses no committed document.
    /// </summary>
    [Collection(nameof(Issue3096InterruptCollection))]
    public class Issue3096_Interrupt_Tests
    {
        // More than a query answers from memory: its reader stays open, and a write under it is pinned.
        private const int Count = 200;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Interrupted_dispose_does_not_close_the_engine_under_a_running_write(bool pinned)
        {
            using var file = new TempFile();
            var engine = Seed(file.Filename);
            using var writing = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            Exception failure = null, disposeFailure = null;
            var isInterruptKept = false;

            // Yields one document, then holds the write open inside its transaction.
            IEnumerable<BsonDocument> Documents()
            {
                yield return new BsonDocument { ["_id"] = 501 };
                writing.Set();
                finish.Wait(Bound);
                yield return new BsonDocument { ["_id"] = 502 };
            }

            var writer = Start(() =>
            {
                try
                {
                    // A write under an open reader of its thread is pinned.
                    using var reader = pinned ? engine.Query("rows", new Query()) : null;
                    reader?.Read();
                    engine.Insert("rows", Documents(), BsonAutoId.Int32);
                }
                catch (Exception ex) { failure = ex; }
            });
            writing.Wait(Bound).Should().BeTrue();
            HasPin(engine).Should().Be(pinned);

            var disposer = Start(() =>
            {
                try { engine.Dispose(); }
                catch (Exception ex) { disposeFailure = ex; }
                try { Thread.Sleep(1); }
                catch (ThreadInterruptedException) { isInterruptKept = true; }
            });
            WaitUntilBlocked(disposer);
            disposer.Interrupt();
            var isEarly = disposer.Join(500);
            finish.Set();

            writer.Join(Bound).Should().BeTrue();
            disposer.Join(Bound).Should().BeTrue();
            isEarly.Should().BeFalse("the write still uses the engine");
            failure.Should().BeNull();
            disposeFailure.Should().BeNull();
            isInterruptKept.Should().BeTrue("the interrupt is for the thread, not for the wait");
            VerifyReopen(file.Filename, 501, 502);
        }

        /// <summary>The engine of the connection was closed, and the step around it fails: on the holder of a pin, or in Dispose itself.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Early_failure_of_dispose_releases_the_database(bool pinned)
        {
            using var file = new TempFile();
            var engine = Seed(file.Filename);
            using var idle = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            engine.PinIdleLimit = engine.PinHoldLimit = TimeSpan.FromMinutes(10);
            Exception failure = null;
            var owner = Start(() =>
            {
                try
                {
                    // Dispose finds a pin, or a transaction with its engine, and ends it.
                    if (pinned)
                    {
                        var reader = engine.Query("rows", new Query());
                        reader.Read();
                        engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 501 } }, BsonAutoId.Int32);
                        idle.Set();
                        finish.Wait(Bound);
                        reader.Dispose();
                        return;
                    }
                    engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 501 } }, BsonAutoId.Int32);
                    engine.BeginTrans();
                    engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 999 } }, BsonAutoId.Int32);
                    idle.Set();
                    finish.Wait(Bound);
                }
                catch (Exception ex) { failure = ex; }
                finally { idle.Set(); }
            });
            idle.Wait(Bound).Should().BeTrue();
            failure.Should().BeNull();
            HasPin(engine).Should().Be(pinned);

            var hits = 0;
            SharedOwnershipEvents.CoreStage = (connection, core, stage) =>
            {
                // Once: a later cleanup step opens and closes an engine of its own.
                if (connection != engine || stage != SharedOwnershipEvents.Closed || hits++ > 0) return;
                throw new IOException("simulated close failure");
            };
            Exception error = null;
            try
            {
                var disposer = Start(() => error = Record.Exception(() => engine.Dispose()));
                disposer.Join(Bound).Should().BeTrue();
            }
            finally { SharedOwnershipEvents.CoreStage = null; }
            hits.Should().BePositive();
            error.Should().BeOfType<IOException>().Which.Message.Should().Be("simulated close failure");

            // The thread that owned the pin or the transaction is still alive: only Dispose can have released the database.
            VerifyReopen(file.Filename, 501);
            finish.Set();
            owner.Join(Bound).Should().BeTrue();
        }

        private static bool HasPin(SharedEngine engine) =>
            typeof(SharedEngine).GetField("_pin", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine) != null;

        private static SharedEngine Seed(string filename)
        {
            var engine = new SharedEngine(new EngineSettings { Filename = filename });
            engine.Insert("rows", Enumerable.Range(1, Count).Select(id => new BsonDocument { ["_id"] = id, ["payload"] = new string('p', 200) }), BsonAutoId.Int32);
            return engine;
        }

        /// <summary>Another connection gets the database in time, finds the documents, and can write; so does the next one.</summary>
        private static void VerifyReopen(string filename, params int[] ids)
        {
            Exception error = null;
            var other = Start(() => error = Record.Exception(() =>
            {
                for (var round = 0; round < 2; round++)
                {
                    using var db = new LiteDatabase(new ConnectionString { Filename = filename, Connection = ConnectionType.Shared });
                    db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, Count).Concat(ids).Concat(Enumerable.Range(1000, round)));
                    db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1000 + round });
                }
            }));
            other.Join(Bound).Should().BeTrue("the disposed connection owns nothing any more");
            error.Should().BeNull();
        }

        private static Thread Start(Action action)
        {
            var thread = new Thread(() => action()) { IsBackground = true };
            thread.Start();
            return thread;
        }

        private static void WaitUntilBlocked(Thread thread)
        {
            SpinWait.SpinUntil(() => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0, Bound).Should().BeTrue();
            // Past the short waits on the way there.
            Thread.Sleep(100);
        }
    }
}
