using System;
using System.IO;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A read whose ReadTransform stops the core discards the owner's explicit transaction. The
    /// owner's Commit must throw that stop's failure in every order: whether the read ran on the
    /// owner thread or another one, and whether the owner disposed the result (which ends the
    /// facade transaction on the owner thread) before or after its Commit. A Commit returning
    /// false would read as "nothing to commit" while the writes are gone. Rollback rolls back
    /// nothing (false), the loss is reported once, and the owner continues.
    /// </summary>
    [Collection(nameof(SharedAbandonedReaderCollection))]
    public class SharedStoppedTransactionCommit_Tests
    {
        public static TheoryData<bool, bool, bool> Orders() => Rows(oneFile: false);

        private static TheoryData<bool, bool, bool> Rows(bool oneFile)
        {
            var data = new TheoryData<bool, bool, bool>();
            foreach (var offThread in new[] { true, false })
            foreach (var disposeFirst in new[] { true, false })
                data.Add(oneFile, offThread, disposeFirst);
            return data;
        }

#if NET8_0_OR_GREATER
        public static TheoryData<bool, bool, bool> OneFileOrders() => Rows(oneFile: true);

        [OneFileTheory]
        [MemberData(nameof(OneFileOrders))]
        public void One_file_commit_of_a_transaction_a_stopped_core_discarded_throws_the_stop(bool oneFile, bool offThread, bool disposeFirst) =>
            this.Commit_of_a_transaction_a_stopped_core_discarded_throws_the_stop(oneFile, offThread, disposeFirst);

        [OneFileFact]
        public void One_file_commit_that_stops_the_core_reports_its_failure_once() =>
            this.Commit_that_stops_the_core_reports_its_failure_once(oneFile: true);
#endif

        [Theory]
        [MemberData(nameof(Orders))]
        public void Commit_of_a_transaction_a_stopped_core_discarded_throws_the_stop(bool oneFile, bool offThread, bool disposeFirst)
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file.Filename);
            Thread stopper = null;
            Func<string, BsonValue, BsonValue> stopping = (_, row) =>
            {
                if (ReferenceEquals(Thread.CurrentThread, Volatile.Read(ref stopper))) throw new IOException("read stopped the core");
                return row;
            };
            var settings = new EngineSettings { Filename = file.Filename, SharedOneFile = oneFile, ReadTransform = stopping };
            var engine = new SharedEngine(settings);
            try
            {
                engine.BeginTrans().Should().BeTrue();
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                var reader = engine.Query("docs", new Query());
                reader.Should().BeOfType<SharedDataReader>("the result must stream beyond the buffering budget");
                reader.Read().Should().BeTrue();

                Exception read = null;
                if (offThread)
                {
                    var thread = new Thread(() => read = Record.Exception(() => reader.Read())) { IsBackground = true };
                    Volatile.Write(ref stopper, thread);
                    thread.Start();
                    thread.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
                }
                else
                {
                    Volatile.Write(ref stopper, Thread.CurrentThread);
                    read = Record.Exception(() => reader.Read());
                }
                Volatile.Write(ref stopper, null);
                read.Should().BeOfType<IOException>("the read must actually stop the core");

                if (disposeFirst) reader.Dispose();
                var commit = Record.Exception(() => engine.Commit());
                if (!disposeFirst) reader.Dispose();
                commit.Should().BeOfType<IOException>("a commit whose work a stopped core discarded reports the loss")
                    .Which.Message.Should().Contain("read stopped the core");

                engine.Rollback().Should().BeFalse("the loss was reported once; nothing is left to roll back");
                engine.Commit().Should().BeFalse("no transaction is open any more");

                using (var peer = new SharedEngine(settings.Clone()))
                {
                    Exception peerError = null;
                    var write = new Thread(() => peerError = Record.Exception(() =>
                        peer.Insert("peer", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32))) { IsBackground = true };
                    write.Start();
                    write.Join(TimeSpan.FromSeconds(10)).Should().BeTrue("the discarded transaction holds no ownership");
                    peerError.Should().BeNull();
                }
                engine.BeginTrans().Should().BeTrue();
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 3 } }, BsonAutoId.Int32);
                engine.Commit().Should().BeTrue();
            }
            finally { engine.Dispose(); }

            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("docs").Count().Should().Be(160);
            db.GetCollection("other").FindAll().Should().ContainSingle().Which["_id"].AsInt32.Should().Be(3);
            db.GetCollection("peer").Count().Should().Be(1);
        }

        /// <summary>
        /// A transaction a stopped core discarded is reported only to its own owner thread, and only
        /// once; another thread's completion (refused as foreign) does not consume it.
        /// </summary>
        [Fact]
        public void Loss_is_reported_to_the_owner_thread_only()
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file.Filename);
            Thread stopper = null;
            Func<string, BsonValue, BsonValue> stopping = (_, row) =>
            {
                if (ReferenceEquals(Thread.CurrentThread, Volatile.Read(ref stopper))) throw new IOException("read stopped the core");
                return row;
            };
            using var engine = new SharedEngine(new EngineSettings { Filename = file.Filename, SharedOneFile = false, ReadTransform = stopping });
            engine.BeginTrans().Should().BeTrue();
            engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            var reader = engine.Query("docs", new Query());
            reader.Read().Should().BeTrue();
            Volatile.Write(ref stopper, Thread.CurrentThread);
            Record.Exception(() => reader.Read()).Should().BeOfType<IOException>();
            Volatile.Write(ref stopper, null);
            reader.Dispose();

            Exception foreign = null;
            bool? foreignRollback = null;
            var other = new Thread(() =>
            {
                foreign = Record.Exception(() => engine.Commit());
                foreignRollback = engine.Rollback();
            }) { IsBackground = true };
            other.Start();
            other.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
            foreign.Should().BeNull("another thread has no transaction here and no loss to report");
            foreignRollback.Should().BeFalse();

            Record.Exception(() => engine.Commit()).Should().BeOfType<IOException>();
            engine.Commit().Should().BeFalse();
        }

        private static (SharedEngine Engine, IBsonDataReader Reader) Stopped(TempFile file, bool oneFile, out EngineSettings settings)
        {
            Thread stopper = null;
            Func<string, BsonValue, BsonValue> stopping = (_, row) =>
            {
                if (ReferenceEquals(Thread.CurrentThread, Volatile.Read(ref stopper))) throw new IOException("read stopped the core");
                return row;
            };
            settings = new EngineSettings { Filename = file.Filename, SharedOneFile = oneFile, ReadTransform = stopping };
            var engine = new SharedEngine(settings);
            engine.BeginTrans().Should().BeTrue();
            engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            var reader = engine.Query("docs", new Query());
            reader.Read().Should().BeTrue();
            Volatile.Write(ref stopper, Thread.CurrentThread);
            Record.Exception(() => reader.Read()).Should().BeOfType<IOException>();
            Volatile.Write(ref stopper, null);
            reader.Dispose();
            return (engine, reader);
        }

        /// <summary>A new BeginTrans supersedes an unreported loss: the new transaction commits normally.</summary>
        [Fact]
        public void New_transaction_after_an_unreported_loss_commits()
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file.Filename);
            var (engine, _) = Stopped(file, oneFile: false, out _);
            using (engine)
            {
                engine.BeginTrans().Should().BeTrue();
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
                engine.Commit().Should().BeTrue("the earlier loss belongs to a transaction the owner replaced");
            }
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("other").FindAll().Should().ContainSingle().Which["_id"].AsInt32.Should().Be(2);
        }

        /// <summary>
        /// The loss is reported even when the owner's completion cannot acquire the connection's
        /// ownership because another connection's transaction holds the database.
        /// </summary>
        [Fact]
        public void Loss_is_reported_while_another_connection_holds_the_database()
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file.Filename);
            var (engine, _) = Stopped(file, oneFile: false, out var settings);
            using var peer = new SharedEngine(settings.Clone());
            using var holding = new ManualResetEventSlim();
            using var done = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                peer.BeginTrans();
                holding.Set();
                done.Wait(TimeSpan.FromSeconds(30));
                peer.Rollback();
            }) { IsBackground = true };
            holder.Start();
            try
            {
                holding.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                Record.Exception(() => engine.Commit()).Should().BeOfType<IOException>()
                    .Which.Message.Should().Contain("read stopped the core");
                engine.Commit().Should().BeFalse();
            }
            finally
            {
                done.Set();
                holder.Join(TimeSpan.FromSeconds(10));
                engine.Dispose();
            }
        }

        /// <summary>
        /// A Commit that stops the core itself reports that failure from the Commit, and only there:
        /// the next Commit has nothing to report.
        /// </summary>
        [Theory]
        [InlineData(false)]
        public void Commit_that_stops_the_core_reports_its_failure_once(bool oneFile)
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file.Filename);
            using (var engine = new SharedEngine(new EngineSettings { Filename = file.Filename, SharedOneFile = oneFile }))
            {
                engine.BeginTrans().Should().BeTrue();
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                var any = BindingFlags.Instance | BindingFlags.NonPublic;
                var core = (LiteEngine)typeof(SharedEngine).GetField("_engine", any).GetValue(engine);
                var state = (EngineState)typeof(LiteEngine).GetField("_state", any).GetValue(core);
                state.SimulateDiskWriteFail = _ => throw new IOException("commit write failed");
                Record.Exception(() => engine.Commit()).Should().NotBeNull("the commit's own write failed");
                state.SimulateDiskWriteFail = null;
                engine.Commit().Should().BeFalse("the failed commit already reported its loss");
                engine.Rollback().Should().BeFalse();
            }
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("other").Count().Should().Be(0);
        }
    }
}
