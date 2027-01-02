using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    // Which failure a report names, that it comes once, and which logs are left without a failure.
    public partial class Issue3047FailedClose_Tests
    {
        private static LiteDatabase OpenOptedOut(Database file, int linger = 0) => new LiteDatabase(new ConnectionString
        {
            Filename = file.Filename, Connection = ConnectionType.Shared, SharedLinger = linger, DurableCommits = false
        });

        private static SyncErrno FailEverySync(Database file) =>
            new SyncErrno(path => path == file.Filename || path == file.Log ? EIO : 0);

#if NET8_0_OR_GREATER
        /// <summary>
        /// The writer's tenure ends on its own or by Dispose, and its close fails. The final close then refuses to run,
        /// for every connection of this process: that is still the one failure.
        /// </summary>
        [OneFileTheory]
        [InlineData(0, false)]
        [InlineData(0, true)]
        [InlineData(500, false)]
        [InlineData(500, true)]
        public void One_failure_is_one_report_whoever_leaves_last(int idle, bool second)
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = OpenOptedOut(file);
            using var reader = second ? OpenOptedOut(file) : null;
            reader?.GetCollection("rows").Count().Should().Be(1);
            db.GetCollection("rows").Insert(Row(1));
            using (FailEverySync(file))
            {
                Thread.Sleep(idle);
                db.Dispose();
                reader?.Dispose();
            }
            var report = events.All.Should().ContainSingle().Subject;
            report.Id.Should().Be(7);
            report.Message.Should().Contain("Device sync of");
            file.VerifyAtLeast(0);
        }

        /// <summary>
        /// A writer that ended inside its transaction leaves work that only the next open may repair. The final close
        /// runs no checkpoint, so the application hears that the log is needed, except if it wants no checkpoints.
        /// </summary>
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Final_close_after_a_writer_that_ended_early_reports_the_log(bool checkpointOff)
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = OpenOptedOut(file);
            if (checkpointOff) db.CheckpointSize = 0;
            var writer = new Thread(() =>
            {
                db.GetCollection("rows").Insert(Row(1));
                db.BeginTrans();
                db.GetCollection("rows").Insert(Row(2));
            });
            writer.Start();
            writer.Join();
            db.Dispose();
            if (checkpointOff) events.All.Should().BeEmpty();
            else
            {
                var report = events.All.Should().ContainSingle().Subject;
                report.Log.Should().Be("kept");
                report.Message.Should().Contain("earlier writer, in this or another process, failed");
            }
            new FileInfo(file.Log).Length.Should().BeGreaterThan(0);
            file.VerifyAtLeast(0, 1);
        }

        /// <summary>The disk fails while the connection is idle between two calls, so the open for the next call meets it.</summary>
        [OneFileFact]
        public void Failure_of_an_open_is_named_by_Dispose()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = file.Open("shared");
            db.GetCollection("rows").Insert(Row(1));
            Thread.Sleep(700);
            using (new SyncErrno(path => path == file.Log ? EIO : 0))
            {
                Action insert = () => db.GetCollection("rows").Insert(Row(2));
                insert.Should().Throw<IOException>();
                insert.Should().Throw<IOException>();
            }
            db.Dispose();
            var report = events.All.Should().ContainSingle().Subject;
            report.Message.Should().StartWith("Device sync of");
            report.Log.Should().Be("kept");
            file.VerifyAtLeast(0, 1);
        }

        /// <summary>
        /// A failure that a later open recovered from is over: a writer that then ends early is news.
        /// </summary>
        [OneFileFact]
        public void Recovered_failure_hides_no_later_one()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = OpenOptedOut(file);
            db.GetCollection("rows").Insert(Row(1));
            using (FailEverySync(file)) WaitFor(() => events.All.Length != 0).Should().BeTrue("the idle tenure ends");
            db.GetCollection("rows").Insert(Row(2));
            var writer = new Thread(() =>
            {
                db.GetCollection("rows").Insert(Row(3));
                db.BeginTrans();
                db.GetCollection("rows").Insert(Row(4));
            });
            writer.Start();
            writer.Join();
            db.Dispose();
            events.All.Should().HaveCount(2);
            events.All[0].Message.Should().Contain("Device sync of");
            events.All[1].Message.Should().Contain("earlier writer, in this or another process, failed");
            file.VerifyAtLeast(0);
        }

        /// <summary>The finalizer of an abandoned connection closes the files, but never runs the application's listener.</summary>
        [OneFileTheory]
        [InlineData(0)]
        [InlineData(1500)]
        public void Finalizer_leaves_the_report_to_the_thread_pool(int idle)
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var pool = false;
            events.Raised = () => pool = Thread.CurrentThread.IsThreadPoolThread;
            Abandon(idle);
            using (new SyncErrno(path => path == file.Filename ? EIO : 0))
                WaitFor(() => events.All.Length != 0 && pool).Should().BeTrue();
            events.All.Should().ContainSingle().Which.Log.Should().Be("kept");
            file.VerifyRows(0, 1);

            [MethodImpl(MethodImplOptions.NoInlining)]
            void Abandon(int milliseconds)
            {
                file.Open("shared").GetCollection("rows").Insert(Row(1));
                Thread.Sleep(milliseconds);
            }
        }
#endif

        /// <summary>A process that was killed inside a call left the mutex abandoned: only the next open may repair the files.</summary>
        [Theory]
        [InlineData("shared-legacy", false)]
        [InlineData("shared-legacy", true)]
#if NET8_0_OR_GREATER
        [InlineData("shared", false)]
        [InlineData("shared", true)]
#endif
        public void Final_close_after_a_killed_process_reports_the_log(string kind, bool checkpointOff)
        {
            if (NeedsOneFile(kind)) return; // 32-bit Windows
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = file.Open(kind);
            if (checkpointOff) db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Row(1));
            // The connection's own hold of the mutex ends when it is idle.
            using var mutex = SharedMutexFactory.Create(SharedMutexNameFactory.Create(file.Filename, SharedMutexNameStrategy.Default));
            var killed = new Thread(() => mutex.WaitOne(TimeSpan.FromSeconds(30)));
            killed.Start();
            killed.Join();
            db.Dispose();
            if (checkpointOff)
            {
                events.All.Should().BeEmpty("the log is left by choice");
                return;
            }
            var report = events.All.Should().ContainSingle().Subject;
            report.Id.Should().Be(7);
            report.Log.Should().Be("kept");
            report.Message.Should().Contain("earlier writer, in this or another process, failed");
            file.VerifyRows(0, 1);
        }

        /// <summary>
        /// A killed process leaves the mutex abandoned, but nothing in the log is waiting for a checkpoint, or it waits by
        /// choice: also a connection that only read knows that choice.
        /// </summary>
        [Theory]
        [InlineData("shared-legacy", "empty-log")]
        [InlineData("shared-legacy", "checkpoint-off")]
#if NET8_0_OR_GREATER
        [InlineData("shared", "empty-log")]
        [InlineData("shared", "checkpoint-off")]
#endif
        public void Final_close_after_a_killed_process_without_need_for_the_log_reports_nothing(string kind, string log)
        {
            if (NeedsOneFile(kind)) return; // 32-bit Windows
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            using (var writer = file.Open(kind))
            {
                if (log == "checkpoint-off") writer.CheckpointSize = 0;
                writer.GetCollection("rows").Insert(Row(1));
            }
            (File.Exists(file.Log) && new FileInfo(file.Log).Length > 0).Should().Be(log == "checkpoint-off");
            var db = file.Open(kind);
            db.GetCollection("rows").Count().Should().Be(2);
            using var mutex = SharedMutexFactory.Create(SharedMutexNameFactory.Create(file.Filename, SharedMutexNameStrategy.Default));
            var killed = new Thread(() => mutex.WaitOne(TimeSpan.FromSeconds(30)));
            killed.Start();
            killed.Join();
            db.Dispose();
            events.All.Should().BeEmpty();
            file.VerifyAtLeast(0, 1);
        }

        /// <summary>
        /// Two threads dispose one connection, and the second holds a lock that the listener wants. The first Dispose lets
        /// the second go before it reports.
        /// </summary>
        [Theory]
        [InlineData("direct")]
        [InlineData("shared-legacy")]
        [InlineData("shared-legacy-engine")]
#if NET8_0_OR_GREATER
        [InlineData("shared")]
        [InlineData("shared-linger")]
#endif
        public void Listener_does_not_hold_up_a_second_Dispose(string kind)
        {
            if (NeedsOneFile(kind)) return; // 32-bit Windows
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var application = new object();
            using var reporting = new ManualResetEventSlim();
            events.Raised = () => { reporting.Set(); lock (application) { } };
            var legacy = file.Settings();
            legacy.SharedOneFile = false;
            var db = kind == "shared-linger" ? OpenOptedOut(file, 60000)
                : kind == "shared-legacy-engine" ? new LiteDatabase(new SharedEngine(legacy)) : file.Open(kind);
            db.GetCollection("rows").Insert(Row(1));
            using (FailEverySync(file))
            {
                var first = new Thread(db.Dispose);
                var second = new Thread(db.Dispose) { IsBackground = true };
                lock (application)
                {
                    first.Start();
                    reporting.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                    second.Start();
                    second.Join(TimeSpan.FromSeconds(8)).Should().BeTrue("it would otherwise wait for its limit of 10 seconds");
                }
                first.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
                LiteDatabase.ReleaseIdle(file.Filename);
            }
            events.All.Should().Contain(e => e.Message.Contains("Device sync of"));
            file.VerifyAtLeast(0);
        }

        /// <summary>
        /// A close that meets a call in its last moment must not close the streams which that call has just returned: the
        /// final checkpoint reads through them.
        /// </summary>
        [Fact]
        public void Call_that_ends_during_Dispose_does_not_fail_the_final_checkpoint()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var settings = file.Settings();
            settings.BypassDirectHost = true;
            var engine = new LiteEngine(settings);
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            var disk = (DiskService)typeof(LiteEngine).GetField("_disk",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(engine);
            // Each origin once, so that every stream is open and goes back to its pool.
            var reader = disk.GetReader();
            foreach (var origin in new[] { FileOrigin.Data, FileOrigin.Log }) reader.ReadPage(0, false, origin).Release();
            reader.Dispose();
            reader.Abandon();
            engine.Dispose();
            events.All.Should().BeEmpty();
            File.Exists(file.Log).Should().BeFalse();
            file.VerifyDataFileAlone(0, 1);
        }

        /// <summary>A database that cannot be opened any more is no closed one.</summary>
        [Fact]
        public void Damage_that_the_final_close_meets_is_reported()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = file.Open("shared-legacy");
            db.GetCollection("rows").Insert(Row(1));
            using (var stream = new FileStream(file.Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                stream.Write(new byte[8192 * 2], 0, 8192 * 2);
            db.Dispose();
            events.All.Should().ContainSingle().Which.Id.Should().Be(7);
        }

        /// <summary>The interrupt that stopped the engine went to its caller. Dispose must not send it to another thread.</summary>
        [Fact]
        public void Interrupt_that_stopped_the_engine_is_not_repeated_by_Dispose()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var engine = new LiteEngine(file.Settings());
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            engine.SimulateDataWriteFail = page => throw new ThreadInterruptedException(Failure);
            Exception first = null;
            var interrupted = false;
            var other = new Thread(() =>
            {
                first = Record.Exception(() => engine.Checkpoint());
                Record.Exception(() => Thread.Sleep(5));
                engine.Dispose();
                interrupted = Record.Exception(() => Thread.Sleep(5)) != null;
            });
            other.Start();
            other.Join();
            first.Should().NotBeNull();
            interrupted.Should().BeFalse();
            events.All.Should().ContainSingle().Which.Log.Should().Be("kept");
            file.VerifyRows(0, 1);
        }

        /// <summary>An engine that a failure stopped has nothing to report if no commit is waiting in the log for a checkpoint.</summary>
        [Theory]
        [InlineData("empty-log")]
        [InlineData("checkpoint-off")]
        [InlineData("read-only")]
        public void Dispose_after_a_stop_without_need_for_the_log_reports_nothing(string kind)
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var settings = file.Settings();
            if (kind != "empty-log")
            {
                using var writer = new LiteEngine(file.Settings());
                writer.Pragma(Pragmas.CHECKPOINT, 0);
                writer.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            }
            settings.ReadOnly = kind == "read-only";
            var engine = new LiteEngine(settings);
            var state = (EngineState)typeof(LiteEngine).GetField("_state",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(engine);
            state.Handle(new IOException(Failure));
            engine.Dispose();
            events.All.Should().BeEmpty();
        }

        /// <summary>
        /// A Dispose from inside the teardown after a failure cannot wait for it. The report still comes, from another thread.
        /// </summary>
        [Fact]
        public void Dispose_from_inside_the_teardown_is_reported_when_that_ends()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var settings = file.Settings();
            settings.BypassDirectHost = true;
            var engine = new LiteEngine(settings);
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            var state = (EngineState)typeof(LiteEngine).GetField("_state",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(engine);
            state.CloseBegun = engine.Dispose;
            var pool = false;
            events.Raised = () => pool = Thread.CurrentThread.IsThreadPoolThread;
            state.SimulateDiskWriteFail = page => throw new IOException(Failure);
            Action insert = () => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32);
            insert.Should().Throw<IOException>();
            engine.Dispose();
            WaitFor(() => events.All.Length != 0 && pool).Should().BeTrue("the failed call may still hold locks");
            var report = events.All.Should().ContainSingle().Subject;
            report.Message.Should().Be(Failure);
            report.Log.Should().Be("kept");
            file.VerifyRows(0, 1);
        }

#if NET8_0_OR_GREATER
        /// <summary>A rebuild refuses to go on after a close that failed. Its caller gets that error, and the log is still needed.</summary>
        [OneFileTheory]
        [InlineData(ConnectionType.Direct, 0, "data")]
        [InlineData(ConnectionType.Direct, 0, "log")]
        [InlineData(ConnectionType.Shared, 0, "data")]
        [InlineData(ConnectionType.Shared, 0, "log")]
        [InlineData(ConnectionType.Shared, 60000, "data")]
        [InlineData(ConnectionType.Shared, 60000, "log")]
        public void Failed_close_that_ends_a_rebuild_is_reported_once(ConnectionType connection, int linger, string failing)
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = new LiteDatabase(new ConnectionString
            {
                Filename = file.Filename, Connection = connection, SharedOneFile = true, SharedLinger = linger
            });
            db.GetCollection("rows").Insert(Row(1));
            // A Shared call checkpoints at its end only if its log is long enough.
            for (var i = 0; i < SharedEngine.CLOSE_CHECKPOINT_PAGES && connection == ConnectionType.Shared; i++) db.GetCollection("rows").Update(Row(1));
            var target = failing == "log" ? file.Log : file.Filename;
            using (new SyncErrno(path => path == target ? ENOSPC : 0))
            {
                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<AggregateException>().WithMessage("Mapped rebuild refused*");
                db.Dispose();
            }
            new FileInfo(file.Log).Length.Should().BeGreaterThan(0);
            var report = events.All.Should().ContainSingle().Subject;
            report.Id.Should().Be(7);
            report.Message.Should().Contain("Device sync of");
            report.Log.Should().Be("kept");
            file.VerifyRows(0, 1);
        }
#endif

        /// <summary>A rebuild closes the database first. If both fail, the caller gets the rebuild's error and the event has the other.</summary>
        [Fact]
        public void Failed_close_of_a_failed_rebuild_is_reported()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = file.Open("direct");
            db.GetCollection("rows").Insert(Row(1));
            using (new SyncErrno(path => EIO))
            {
                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<IOException>();
                db.Dispose();
            }
            var report = events.All.Should().ContainSingle().Subject;
            report.Message.Should().Contain("Device sync of");
            report.Log.Should().Be("kept");
            file.VerifyRows(0, 1);
        }

        /// <summary>The cleanup of abandoned databases goes on while a listener for one of them runs.</summary>
        [Fact]
        public void Listener_does_not_keep_other_abandoned_databases_open()
        {
            using var file = new Database(null);
            using var other = new Database(null);
            using var events = new CloseEvents(file.Filename);
            using var otherEvents = new CloseEvents(other.Filename);
            var free = 0;
            // Whichever is reported first waits for the other one to be closed.
            events.Raised = () => { if (Closes(other)) Interlocked.Increment(ref free); };
            otherEvents.Raised = () => { if (Closes(file)) Interlocked.Increment(ref free); };
            using (new SyncErrno(path => path == file.Filename || path == other.Filename ? EIO : 0))
            {
                Abandon(file, other);
                WaitFor(() => events.All.Length != 0 && otherEvents.All.Length != 0).Should().BeTrue();
                WaitFor(() => Volatile.Read(ref free) == 2).Should().BeTrue();
            }

            static bool Closes(Database one)
            {
                for (var until = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < until; Thread.Sleep(20))
                {
                    try { using (new FileStream(one.Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true; }
                    catch (IOException) { /* Still open. */ }
                }
                return false;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void Abandon(params Database[] files)
            {
                foreach (var one in files) new LiteEngine(one.Settings()).Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            }
        }

        private static bool WaitFor(Func<bool> done)
        {
            for (var until = DateTime.UtcNow.AddSeconds(30); !done();)
            {
                if (DateTime.UtcNow > until) return false;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(20);
            }
            return true;
        }
    }
}
