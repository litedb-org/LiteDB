using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    // What a listener does with a database of which a close failed.
    public partial class Issue3047FailedClose_Tests
    {
        /// <summary>
        /// The disk still fails when the listener uses the database, as it may, so its own close fails as well. That does
        /// not call the listener again inside itself, which ended the process with a stack overflow.
        /// </summary>
        [Theory]
        [InlineData("direct", "itself", "log")]
        [InlineData("direct", "thread", "log")]
        [InlineData("direct", "itself", "data")]
        [InlineData("shared-legacy", "itself", "log")]
        [InlineData("shared-legacy", "itself", "data")]
        [InlineData("shared-legacy", "thread", "data")]
        [InlineData("shared-legacy", "task", "data")]
#if NET8_0_OR_GREATER
        [InlineData("shared", "itself", "log")]
        [InlineData("shared", "itself", "data")]
        [InlineData("shared", "thread", "data")]
#endif
        public void Listener_that_meets_the_failure_again_is_not_called_inside_itself(string kind, string runs, string failing)
        {
            if (NeedsOneFile(kind)) return; // 32-bit Windows
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            int calls = 0, nested = 0, deepest = 0;
            void Use()
            {
                try { using var again = file.Open(kind); again.GetCollection("rows").Count(); }
                catch (FileSyncException) { /* On this disk an open can fail as well. */ }
            }
            events.Raised = () =>
            {
                calls++;
                deepest = Math.Max(deepest, ++nested);
                try
                {
                    if (calls > 20) return; // A stack overflow would end the test run.
                    if (runs == "itself") Use();
                    else if (runs == "task") Task.Run(Use).GetAwaiter().GetResult();
                    else
                    {
                        var thread = new Thread(Use);
                        thread.Start();
                        thread.Join();
                    }
                }
                finally { nested--; }
            };
            for (var round = 1; round <= 2; round++)
            {
                var db = file.Open(kind);
                db.GetCollection("rows").Insert(Row(round));
                using (new SyncErrno(path => path == (failing == "log" ? file.Log : file.Filename) ? ENOSPC : 0)) db.Dispose();
                deepest.Should().Be(1);
                events.All.Length.Should().Be(round, "the next failure after the listener returned is news");
            }
            events.All.Should().OnlyContain(report => report.Id == 7);
            file.VerifyRows(0, 1, 2);
        }

        /// <summary>Another database that a listener closes is not the one it was told about.</summary>
        [Fact]
        public void Failed_close_of_another_database_inside_a_listener_is_reported()
        {
            using var file = new Database(null);
            using var other = new Database(null);
            using var events = new CloseEvents(file.Filename);
            using var others = new CloseEvents(other.Filename);
            void Close(Database database)
            {
                using var db = database.Open("shared-legacy");
                db.GetCollection("rows").Insert(Row(1));
            }
            var calls = 0;
            events.Raised = () => { if (calls++ < 20) Close(other); };
            others.Raised = () => { if (calls++ < 20) using (var db = file.Open("shared-legacy")) db.GetCollection("rows").Count(); };
            using (new SyncErrno(path => path == file.Filename || path == other.Filename ? ENOSPC : 0)) Close(file);
            events.All.Should().ContainSingle();
            others.All.Should().ContainSingle();
            file.VerifyRows(0, 1);
            other.VerifyRows(0, 1);
        }

        /// <summary>A thread that a listener started and did not wait for is no longer part of it.</summary>
        [Fact]
        public void Failure_on_a_thread_that_outlives_the_listener_is_reported()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            using var returned = new ManualResetEventSlim();
            Thread later = null;
            events.Raised = () =>
            {
                if (later != null) return;
                later = new Thread(() =>
                {
                    returned.Wait(TimeSpan.FromSeconds(30));
                    using var db = file.Open("shared-legacy");
                    db.GetCollection("rows").Count();
                });
                later.Start();
            };
            using (new SyncErrno(path => path == file.Filename ? ENOSPC : 0))
            {
                using (var db = file.Open("shared-legacy")) db.GetCollection("rows").Insert(Row(1));
                events.All.Should().ContainSingle();
                returned.Set();
                later.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
            }
            events.All.Should().HaveCount(2);
            file.VerifyRows(0, 1);
        }

        /// <summary>Some closes leave their report to another thread. It is still the listener's own failure.</summary>
        [Fact]
        public void Report_that_a_listener_leaves_to_another_thread_is_not_raised()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            void Fail(string failure) => LiteDB.Client.Shared.CloseReports.RaiseLater(
                () => LiteDB.Client.Shared.CloseReports.Add(file.Settings(), new[] { new IOException(failure) }));
            var calls = 0;
            events.Raised = () =>
            {
                if (calls >= 20) return;
                Fail("inside the listener");
                Interlocked.Increment(ref calls);
            };
            Fail("first");
            WaitFor(() => Volatile.Read(ref calls) != 0).Should().BeTrue();
            events.Raised = null;
            Fail("after it");
            WaitFor(() => events.All.Any(report => report.Message == "after it")).Should().BeTrue();
            events.All.Should().HaveCount(2);
        }

        /// <summary>Nothing tells that two streams read the same file, so only the depth ends this.</summary>
        [Fact]
        public void Listener_that_opens_a_stream_database_again_ends()
        {
            using var events = new CloseEvents("");
            int nested = 0, deepest = 0;
            void Close()
            {
                using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
                engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
                engine.SimulateDataWriteFail = page => throw new IOException(Failure);
            }
            events.Raised = () =>
            {
                deepest = Math.Max(deepest, ++nested);
                try { if (nested <= 20) Close(); }
                finally { nested--; }
            };
            Close();
            deepest.Should().Be(LiteDB.Client.Shared.ListenerScope.MAX_DEPTH);
        }

        /// <summary>Event 6 says nothing about the close. A listener that disposes the database then still learns what became of it.</summary>
        [Fact]
        public void Close_inside_a_listener_of_a_failed_checkpoint_is_reported()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = new LiteDatabase(new ConnectionString { Filename = file.Filename });
            db.Pragma("CHECKPOINT", 1);
            events.Raised = () => { if (events.All.Length < 20) db.Dispose(); };
            using (new SyncErrno(path => path == file.Filename ? ENOSPC : 0)) db.GetCollection("rows").Insert(Row(1));
            events.All.Select(report => report.Id).Should().Equal(6, 7);
            file.VerifyAtLeast(0, 1);
        }

        /// <summary>Two stream databases have no name that tells them apart, but they are two databases.</summary>
        [Fact]
        public void Stream_databases_are_told_apart_inside_a_listener()
        {
            using var events = new CloseEvents("");
            void Close(Stream data)
            {
                using var engine = new LiteEngine(new EngineSettings { DataStream = data });
                engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
                engine.SimulateDataWriteFail = page => throw new IOException(Failure);
            }
            Stream first = new MemoryStream(), second = new MemoryStream();
            var calls = 0;
            events.Raised = () =>
            {
                if (calls++ >= 20) return;
                Close(calls == 1 ? second : first);
            };
            Close(first);
            events.All.Count(report => report.Message == Failure).Should().Be(2);
        }
    }
}
