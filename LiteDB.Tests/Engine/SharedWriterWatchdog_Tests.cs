using System;
using System.IO;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    public class SharedWriterWatchdog_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "writer-watchdog-" + Guid.NewGuid().ToString("N"));

        public SharedWriterWatchdog_Tests() => Directory.CreateDirectory(_directory);

        private LiteDatabase Open() => new LiteDatabase(new ConnectionString
        {
            Filename = Path.Combine(_directory, "test.db"), Connection = ConnectionType.Shared
        });

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id };

        [Fact]
        public void Worker_waiting_for_writer_ownership_fails_with_owner_evidence()
        {
            using var db = Open();
            db.GetCollection("docs").Insert(Row(1));
            // This thread keeps the writer ownership: the worker's write waits for it.
            db.BeginTrans().Should().BeTrue();
            var owner = Environment.CurrentManagedThreadId;

            var outcome = SharedWriterWatchdog.Run(db, w => db.GetCollection("docs").Insert(Row(2)),
                TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30));

            outcome.Completed.Should().BeFalse();
            outcome.EndedAfterDispose.Should().BeTrue("disposing the owner ends its ownership");
            outcome.Evidence.Should().Contain("no progress for")
                .And.Contain($"owner=T{owner} ").And.Contain("(the test thread)")
                .And.Contain("transactionRunning=True").And.Contain($"transactionThread=T{owner}")
                .And.Contain("gate=0").And.Contain("mutexWaiters=1")
                .And.Contain("native mutex: HELD");
#if NETFRAMEWORK
            outcome.Evidence.Should().Contain("SharedMutexOwner.Enter", "the worker's stack shows where it waits");
#endif
        }

        [Fact]
        public void Progressing_worker_may_exceed_one_stall_window()
        {
            using var db = Open();
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                for (var step = 0; step < 8; step++)
                {
                    Thread.Sleep(300);
                    w.Step("slept " + step);
                }
            }, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));

            outcome.Completed.Should().BeTrue(outcome.Evidence);
            outcome.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1));
            outcome.Evidence.Should().BeEmpty();
        }

        [Fact]
        public void Ownership_events_of_a_watched_connection_count_as_progress()
        {
            using var db = Open();
            var engine = (SharedEngine)SharedWriterWatchdog.Field<ILiteEngine>(db, "_engine");
            // Each write opens its core, then waits here, then closes it and releases the mutex.
            engine.BeforeCountingUser = () => Thread.Sleep(400);
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                for (var id = 1; id <= 4; id++) db.GetCollection("docs").Insert(Row(id));
            }, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
            engine.BeforeCountingUser = null;

            outcome.Completed.Should().BeTrue(outcome.Evidence);
            outcome.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1), "no step was marked; only the core's events renewed the window");
            db.GetCollection("docs").Count().Should().Be(4);
        }

        [Fact]
        public void Overall_cap_bounds_even_progressing_work()
        {
            using var db = Open();
            db.GetCollection("docs").Insert(Row(1));
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                // Ends once the watchdog disposed the connection.
                while (true)
                {
                    db.GetCollection("docs").Count();
                    w.Step("counted");
                    Thread.Sleep(50);
                }
            }, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1500));

            outcome.Completed.Should().BeFalse();
            outcome.EndedAfterDispose.Should().BeTrue();
            outcome.Error.Should().NotBeNull("the disposed connection refuses the next call");
            outcome.Evidence.Should().Contain("overall cap").And.Contain("step counted");
        }

        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);
    }
}
