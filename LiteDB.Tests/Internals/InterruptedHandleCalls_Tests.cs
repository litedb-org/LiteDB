using System;
using System.IO;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests;
using LiteDB.Utils;
using Xunit;
using static LiteDB.Tests.InterruptedWait;

namespace LiteDB.Internals
{
    [Collection("DirectProcessHost")]
    public class InterruptedHandleCalls_Tests
    {
        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id };

        // An interrupt while the call enters the storage left the transaction, and its lock on the collection, open for good.
        [Theory]
        [InlineData("insert")]
        [InlineData("commit")]
        [InlineData("rollback")]
        [InlineData("dispose")]
        public void An_interrupt_at_the_start_of_a_handle_call_leaves_no_transaction(string call)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            db.Timeout = TimeSpan.FromSeconds(2);
            var engine = (LiteEngine)Field(db, "_engine");
            var calls = Field(Field(engine.GetMonitor(), "_handleOperations"), "_calls");
            Outcome(() =>
            {
                var transaction = db.BeginTransaction();
                transaction.GetCollection("rows").Insert(Row(1));
                using (Arm(calls)) Record.Exception(() =>
                {
                    if (call == "insert") transaction.GetCollection("rows").Insert(Row(2));
                    if (call == "commit") transaction.Commit();
                    if (call == "rollback") transaction.Rollback();
                    if (call == "dispose") transaction.Dispose();
                });
                try { Thread.Sleep(1); } catch (ThreadInterruptedException) { }
                Record.Exception(transaction.Dispose);
            });

            Outcome(() => db.GetCollection("rows").Insert(Row(3))).Should().BeNull();
            ((LockService)Field(engine, "_locker")).TransactionsCount.Should().Be(0);
        }

        // Two threads commit for the first time after the open. One opens the log, the other waits for that.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_interrupted_first_commit_does_not_stop_the_other_connections(bool interrupt)
        {
            using var file = new TempFile();
            using (var seed = new LiteDatabase(file.Filename))
            {
                seed.GetCollection("a").Insert(Row(1));
                seed.GetCollection("b").Insert(Row(1));
            }
            using var one = new LiteDatabase(file.Filename);
            using var two = new LiteDatabase(file.Filename);
            using var bystander = new LiteDatabase(file.Filename);
            var pool = (StreamPool)Field(Field(Field(Field(Field(one, "_engine"), "_host"), "Engine"), "_disk"), "_logPool");
            using var opening = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            pool.BeforeOpen = () => { pool.BeforeOpen = null; opening.Set(); go.Wait(10000); };
            Exception first = null, second = null;
            var a = new Thread(() => first = Record.Exception(() => one.GetCollection("a").Insert(Row(2))));
            var b = new Thread(() => second = Record.Exception(() => two.GetCollection("b").Insert(Row(2))));
            a.Start();
            opening.Wait(10000).Should().BeTrue();
            b.Start();
            Thread.Sleep(300);
            if (interrupt) b.Interrupt();
            Thread.Sleep(200);
            go.Set();
            a.Join(20000).Should().BeTrue();
            b.Join(20000).Should().BeTrue();

            first.Should().BeNull();
            if (!interrupt) second.Should().BeNull();
            Record.Exception(() => bystander.GetCollection("a").Count()).Should().BeNull();
        }

        // D-39: Dispose finishes and gives the interrupt back.
        [Theory]
        [InlineData("connection=direct")]
        [InlineData("connection=shared")]
        [InlineData("connection=shared;shared linger=0")]
        [InlineData("connection=shared;shared one file=false")]
        public void Dispose_on_an_interrupted_thread_finishes_and_returns_the_interrupt(string mode)
        {
            using var file = new TempFile();
            Exception error = null;
            var returned = false;
            var thread = new Thread(() =>
            {
                var db = new LiteDatabase("filename=" + file.Filename + ";" + mode);
                db.GetCollection("a").Insert(Row(1));
                using (var peer = new LiteDatabase("filename=" + file.Filename + ";" + mode))
                {
                    for (var i = 2; i < 20; i++) { peer.GetCollection("a").Insert(Row(i)); db.GetCollection("a").FindById(i); }
                }
                Thread.CurrentThread.Interrupt();
                error = Record.Exception(db.Dispose);
                try { Thread.Sleep(1); } catch (ThreadInterruptedException) { returned = true; }
                LiteDatabase.ReleaseIdle(file.Filename);
            });
            thread.Start();
            thread.Join(60000).Should().BeTrue();
            error.Should().BeNull();
            returned.Should().BeTrue();
            var log = new FileInfo(FileHelper.GetLogFile(file.Filename));
            (log.Exists ? log.Length : 0).Should().Be(0);
        }

        // The close cut off a call that had just returned its streams: the closing checkpoint then got a closed one.
        [Theory]
        [InlineData(null, true)]
        [InlineData("secret", true)]
        [InlineData(null, false)]
        public void A_close_beside_a_call_that_is_ending_writes_every_commit_to_the_data_file(string password, bool returned)
        {
            var data = new MemoryStream();
            LiteEngine Open() => new LiteEngine(new EngineSettings { DataStream = data, Password = password });
            var engine = Open();
            for (var i = 1; i <= 5; i++) engine.Insert("rows", new[] { Row(i) }, BsonAutoId.Int32);
            Thread closing = null;
            TransactionService.AfterCommitStateSet = transaction =>
            {
                TransactionService.AfterCommitStateSet = null;
                if (returned) transaction.Dispose(); // the next step of this call; twice is harmless
                closing = new Thread(engine.Dispose);
                closing.Start();
                SpinWait.SpinUntil(() => transaction.IsCutOff, 10000).Should().BeTrue();
                Thread.Sleep(50); // its reader is cut off right after that
            };
            try { engine.Insert("rows", new[] { Row(6) }, BsonAutoId.Int32).Should().Be(1); }
            finally { TransactionService.AfterCommitStateSet = null; }
            closing.Join(20000).Should().BeTrue();

            using var cold = Open();
            using var reader = cold.Query("rows", new Query());
            var count = 0;
            while (reader.Read()) count++;
            count.Should().Be(6);
        }
    }
}
