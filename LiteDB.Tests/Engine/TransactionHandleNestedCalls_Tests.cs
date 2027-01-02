using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Tests.Engine.TransactionHandleCooperativeWait_Tests;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Ordinary calls that run inside a call of a transaction handle (in its input sequence), while a
    /// checkpoint or another writer wants the database for itself.
    /// </summary>
    public class TransactionHandleNestedCalls_Tests
    {
        private static BsonDocument Big(int id) => new BsonDocument { ["_id"] = id, ["p"] = new string('x', 3000) };

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Automatic_checkpoint_of_a_nested_commit_does_not_stop_the_engine(bool nestedHandle)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            using (var other = new LiteDatabase(file.Filename))
            {
                db.CheckpointSize = 20;
                IEnumerable<BsonDocument> Source()
                {
                    for (var i = 1; i <= 100; i++)
                    {
                        if (nestedHandle)
                        {
                            using var nested = other.BeginTransaction();
                            nested.GetCollection("audit").Insert(Big(i));
                            nested.Commit();
                        }
                        else db.GetCollection("audit").Insert(Big(i));
                        yield return Row(i);
                    }
                }
                using (var handle = db.BeginTransaction())
                {
                    Assert.Equal(100, handle.GetCollection("orders").Insert(Source()));
                    handle.Commit();
                }
                Assert.Equal(100, other.GetCollection("audit").Count());
                Assert.Equal(100, other.GetCollection("orders").Count());
            }
            using var reopened = new LiteDatabase(file.Filename);
            Assert.Equal(100, reopened.GetCollection("audit").Count());
            Assert.Equal(100, reopened.GetCollection("orders").Count());
        }

        [Fact]
        public void Explicit_checkpoint_inside_a_handle_call_does_not_stop_the_engine()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("a").Insert(Row(1));
            var asked = false;
            IEnumerable<BsonDocument> Source()
            {
                Record.Exception(() => db.Checkpoint());
                asked = true;
                yield return Row(1);
            }
            using (var handle = db.BeginTransaction())
            {
                handle.GetCollection("orders").Insert(Source());
                handle.Commit();
            }
            Assert.True(asked);
            Assert.Equal(1, db.GetCollection("orders").Count());
            db.Checkpoint();
        }

        // The second barrier: whatever ends the wait of a checkpoint, nothing was written yet.
        [Fact]
        public void Checkpoint_whose_wait_for_transactions_is_interrupted_does_not_stop_the_engine()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(file.Filename);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("a").Insert(Row(1));
            using var handle = db.BeginTransaction();
            handle.GetCollection("a").Insert(Row(2));
            var waited = false;
            Exception error = null;
            var checkpoint = new Thread(() => error = Record.Exception(() => db.Checkpoint()));
            Gate(engine).ExclusiveWaitBegun = () =>
            {
                waited = true;
                Thread.CurrentThread.Interrupt();
            };
            checkpoint.Start();
            Assert.True(checkpoint.Join(TimeSpan.FromSeconds(30)));
            Gate(engine).ExclusiveWaitBegun = null;

            Assert.True(waited);
            Assert.Null(error); // "not now", and the thread has its interrupt back (D-39)
            handle.Commit();
            db.Checkpoint();
            Assert.Equal(2, db.GetCollection("a").Count());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Nested_call_passes_a_writer_that_waits_for_the_handle_around_it(bool write)
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(file.Filename);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("cfg").Insert(Row(1));
            using var writer = new WaitingWriter(engine);
            IEnumerable<BsonDocument> Source()
            {
                writer.Start();
                if (write) db.GetCollection("cfg").Insert(Row(2));
                Assert.NotNull(db.GetCollection("cfg").FindById(1));
                yield return Row(1);
            }
            using (var handle = db.BeginTransaction())
            {
                handle.GetCollection("orders").Insert(Source());
                Assert.False(writer.Entered);
                handle.Commit();
            }
            writer.Finish();
            Assert.Equal(write ? 2 : 1, db.GetCollection("cfg").Count());
            Assert.Equal(1, db.GetCollection("orders").Count());
        }

        // Otherwise a chain of handles, each begun inside the one before, could keep the writer out for good.
        [Fact]
        public void Handle_begun_while_a_writer_waits_lets_no_other_call_pass()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(file.Filename);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("cfg").Insert(Row(1));
            using var writer = new WaitingWriter(engine);
            ILiteTransaction second = null;
            IEnumerable<BsonDocument> First()
            {
                writer.Start();
                second = db.BeginTransaction();
                yield return Row(1);
            }
            Exception refused = null;
            IEnumerable<BsonDocument> Second()
            {
                refused = Record.Exception(() => db.GetCollection("cfg").FindById(1));
                yield return Row(1);
            }
            using (var first = db.BeginTransaction())
            {
                first.GetCollection("a").Insert(First());
                first.Commit();
            }
            using (second)
            {
                second.GetCollection("b").Insert(Second());
                Assert.IsType<TransactionWaitRefusedException>(refused);
                Assert.False(writer.Entered);
                second.Commit();
            }
            writer.Finish();
            Assert.Equal(1, db.GetCollection("b").Count());
        }

        private static TransactionGate Gate(LiteEngine engine) => (TransactionGate)typeof(LockService)
            .GetField("_transaction", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Locker(engine));

        /// <summary>Maintenance on another thread that asks for exclusive access.</summary>
        private sealed class WaitingWriter : IDisposable
        {
            private readonly ManualResetEventSlim _waiting = new ManualResetEventSlim();
            private readonly LockService _locker;
            private readonly TransactionGate _gate;
            private Task _task;
            private volatile bool _entered;

            internal WaitingWriter(LiteEngine engine)
            {
                _locker = Locker(engine);
                _gate = Gate(engine);
            }

            internal bool Entered => _entered;

            internal void Start()
            {
                _gate.ExclusiveWaitBegun = _waiting.Set;
                _task = Task.Run(() =>
                {
                    _locker.EnterExclusive();
                    _entered = true;
                    _locker.ExitExclusive();
                });
                Assert.True(_waiting.Wait(TimeSpan.FromSeconds(30)));
            }

            internal void Finish()
            {
                Assert.True(_task.Wait(TimeSpan.FromSeconds(30)));
                Assert.True(_entered);
            }

            public void Dispose()
            {
                _gate.ExclusiveWaitBegun = null;
                _waiting.Dispose();
            }
        }
    }
}
