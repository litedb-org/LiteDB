using System;
using System.IO;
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
        public static TheoryData<bool, bool, bool> Orders()
        {
            var data = new TheoryData<bool, bool, bool>();
            foreach (var oneFile in new[] { false, true })
            {
#if !NET8_0_OR_GREATER
                if (oneFile) continue;
#endif
                foreach (var offThread in new[] { true, false })
                foreach (var disposeFirst in new[] { true, false })
                    data.Add(oneFile, offThread, disposeFirst);
            }
            return data;
        }

        [Theory]
        [MemberData(nameof(Orders))]
        public void Commit_of_a_transaction_a_stopped_core_discarded_throws_the_stop(bool oneFile, bool offThread, bool disposeFirst)
        {
#if NET8_0_OR_GREATER
            if (oneFile && OneFileTestPlatform.Reason != null) return;
#endif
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
    }
}
