using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// <c>Dispose</c> returned normally when closing the files failed, and nothing said so (#3047): the application
    /// could copy a data file without its latest commits. It still does not throw, but raises
    /// <c>CloseFailed</c> once, after every close step ran and every lock was given back.
    /// </summary>
    [Trait("Category", "IoSafety")]
    [Collection(NativeFileSyncCollection.Name)]
    public partial class Issue3047FailedClose_Tests
    {
        private const int EIO = 5, ENOSPC = 28;
        private const string Failure = "injected close failure";

        public static IEnumerable<object[]> DirectFailures() =>
            from password in new[] { null, "secret" }
            from failure in new[] { "data-write", "data-sync", "log-sync", "before-index-lock", "before-reclaim" }
            select new object[] { password, failure };

        [Theory]
        [MemberData(nameof(DirectFailures))]
        public void Direct_dispose_reports_the_failed_checkpoint_once_and_the_log_recovers_every_commit(string password, string failure)
        {
            using var file = new Database(password);
            using var events = new CloseEvents(file.Filename);
            var engine = new LiteEngine(file.Settings());
            var db = new LiteDatabase(engine);
            db.GetCollection("rows").Insert(Row(1));
            var hits = 0;
            using (Fail(engine, file, failure, () => hits++))
            {
                db.Dispose();
                hits.Should().Be(1, "the close checkpoint met the failure, and nothing was retried on the failed handle");
                engine.Dispose();
                db.Dispose();
                hits.Should().Be(1, "a later Dispose does nothing");
            }

            var report = events.All.Should().ContainSingle("one failed close is one report").Subject;
            report.Id.Should().Be(7);
            report.Type.Should().Be(failure.EndsWith("sync") ? "LiteDB.FileSyncException" : typeof(IOException).FullName);
            report.Message.Should().Contain(failure.EndsWith("sync") ? "Device sync of" : Failure);
            report.Log.Should().Be("kept");
            new FileInfo(file.Log).Length.Should().BeGreaterThan(0, "the log is the only complete copy");
            file.VerifyRows(0, 1);
        }

        [Theory]
#if NET8_0_OR_GREATER
        [InlineData(null, 0, true)]
        [InlineData("secret", 0, true)]
        [InlineData(null, 60000, true)]
#endif
        [InlineData(null, 0, false)]
        [InlineData("secret", 0, false)]
        public void Shared_dispose_reports_the_failed_final_checkpoint_once(string password, int linger, bool oneFile)
        {
            if (NeedsOneFile(oneFile ? "shared" : "shared-legacy")) return; // 32-bit Windows
            using var file = new Database(password);
            using var events = new CloseEvents(file.Filename);
            var hits = 0;
            var db = file.OpenShared(linger, oneFile);
            // Below the threshold: only the final close checkpoints.
            db.GetCollection("rows").Insert(Row(1));
            new FileInfo(file.Log).Length.Should().BeGreaterThan(0);
            using (new SyncErrno(path =>
            {
                if (path != file.Filename) return 0;
                hits++;
                return EIO;
            }))
            {
                db.Dispose();
                LiteDatabase.ReleaseIdle(file.Filename);
                db.Dispose();
            }
            hits.Should().BeGreaterThan(0, "the final close reached the sync that fails");

            var report = events.All.Should().ContainSingle("one failure is reported once").Subject;
            // With linger on this close has had its own event since before #3047.
            report.Id.Should().Be(linger > 0 ? 1 : 7);
            report.Message.Should().Contain("Device sync of");
            if (linger == 0)
            {
                report.Log.Should().Be("kept");
                report.Type.Should().Be("LiteDB.FileSyncException");
            }
            new FileInfo(file.Log).Length.Should().BeGreaterThan(0);
            file.VerifyRows(0, 1);
        }

        /// <summary>Control: a close that did its work says nothing, also when it cut off a reader or a transaction.</summary>
        [Theory]
        [InlineData("direct")]
        [InlineData("direct-reader")]
        [InlineData("direct-sorted-reader")]
        [InlineData("direct-transaction")]
        [InlineData("direct-checkpoint-off")]
        [InlineData("direct-readonly")]
#if NET8_0_OR_GREATER
        [InlineData("shared")]
        [InlineData("shared-reader")]
        [InlineData("shared-transaction")]
        [InlineData("shared-linger")]
#endif
        [InlineData("shared-legacy")]
        [InlineData("shared-legacy-reader")]
        [InlineData("shared-legacy-transaction")]
        [InlineData("shared-legacy-checkpoint-off")]
        public void Normal_close_reports_nothing(string kind)
        {
            if (NeedsOneFile(kind)) return; // 32-bit Windows
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = kind == "direct-readonly" ? new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = true })
                : kind.StartsWith("direct") ? new LiteDatabase(new LiteEngine(file.Settings()))
                : file.OpenShared(kind == "shared-linger" ? 60000 : 0, !kind.Contains("legacy"));
            var rows = db.GetCollection("rows");
            // An open result has to be too large to be read ahead.
            var last = kind.EndsWith("reader") ? 200 : 1;
            if (kind != "direct-readonly") rows.Insert(Enumerable.Range(1, last).Select(Row));
            if (kind.EndsWith("checkpoint-off")) db.CheckpointSize = 0;
            // The sort of this one is too large for memory: the open result still reads a temporary file.
            if (kind == "direct-sorted-reader") db.GetCollection("sorted").Insert(
                Enumerable.Range(1, 3000).Select(id => new BsonDocument { ["_id"] = id, ["key"] = new string('k', 500) + id }));
            var reader = kind == "direct-sorted-reader" ? db.Execute("SELECT $ FROM sorted ORDER BY key")
                : kind.EndsWith("reader") ? db.Execute("SELECT $ FROM rows") : null;
            reader?.Read().Should().BeTrue();
            if (kind.EndsWith("transaction"))
            {
                db.BeginTrans().Should().BeTrue();
                rows.Insert(Row(2));
            }

            db.Dispose();
            reader?.Dispose();
            db.Dispose();
            LiteDatabase.ReleaseIdle(file.Filename);

            events.All.Should().BeEmpty();
            if (kind == "direct-readonly") file.VerifyRows(0);
            else if (kind.EndsWith("checkpoint-off")) file.VerifyAtLeast(0, 1);
            else file.VerifyRows(Enumerable.Range(0, last + 1).ToArray());
        }

        /// <summary>The exception that leaves a using block is the application's, not the close's.</summary>
        [Fact]
        public void Failed_close_does_not_hide_the_exception_of_the_using_block()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            Action work = () =>
            {
                using var engine = new LiteEngine(file.Settings());
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.GetCollection("rows").Insert(Row(1));
                engine.SimulateDataWriteFail = page => throw new IOException(Failure);
                throw new InvalidOperationException("the application's own error");
            };
            work.Should().Throw<InvalidOperationException>().WithMessage("the application's own error");
            events.All.Should().ContainSingle().Which.Message.Should().Be(Failure);
            file.VerifyRows(0, 1);
        }

        /// <summary>
        /// The log holds no commit, but the page that the next open repairs the header with. A failure stopped the engine, so
        /// that is still needed.
        /// </summary>
        [Fact]
        public void Log_with_only_a_header_journal_is_reported_after_a_failure()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            engine.Checkpoint();
            var state = (EngineState)typeof(LiteEngine).GetField("_state",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(engine);
            state.Handle(LiteException.InvalidDatafileState("damaged by the test"));
            new FileInfo(file.Log).Length.Should().BeGreaterThan(0);
            engine.Dispose();
            var report = events.All.Should().ContainSingle().Subject;
            report.Log.Should().Be("kept");
            report.Message.Should().Contain("damaged by the test");
        }

        /// <summary>The checkpoint of a rebuild fails, and then the data file cannot be read: the caller gets only that error.</summary>
        [UnixFact]
        public void Failed_close_of_a_rebuild_that_never_started_is_reported()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            engine.CheckpointStage = stage =>
            {
                File.Move(file.Filename, file.Filename + ".moved");
                throw new IOException(Failure);
            };
            Record.Exception(() => engine.Rebuild(null)).Should().NotBeNull();
            engine.Dispose();
            events.All.Should().ContainSingle().Which.Message.Should().Be(Failure);
            // The attempt left an empty file there.
            File.Delete(file.Filename);
            File.Move(file.Filename + ".moved", file.Filename);
            file.VerifyRows(0, 1);
        }

        /// <summary>
        /// The log was deleted under the open database, so its commit is gone. An empty log would mean that the data file
        /// has it.
        /// </summary>
        [UnixFact]
        public void Log_that_somebody_deleted_is_not_reported_as_empty()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = file.Open("direct");
            db.GetCollection("rows").Insert(Row(1));
            File.Delete(file.Log);
            db.Dispose();
            var report = events.All.Should().ContainSingle().Subject;
            report.Id.Should().Be(7);
            report.Log.Should().Be("unknown");
            file.VerifyAtLeast(0);
        }

        /// <summary>A step after the checkpoint fails: the report says that the data file alone is complete.</summary>
        [Fact]
        public void Log_that_cannot_be_removed_is_reported_and_the_data_file_is_complete()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            // The checkpoint succeeds, and the emptied log cannot be removed.
            engine.SimulateBeforeEmptyLogDelete = () => throw new UnauthorizedAccessException(Failure);
            engine.Dispose();
            var report = events.All.Should().ContainSingle().Subject;
            report.Type.Should().Be(typeof(UnauthorizedAccessException).FullName);
            report.Log.Should().Be("empty", "the data file alone is complete");
            file.VerifyDataFileAlone(0, 1);
        }

        /// <summary>A stream database without a log stream keeps its log in memory: a failed final checkpoint loses it.</summary>
        [Fact]
        public void Lost_log_of_a_stream_database_is_reported_as_lost()
        {
            using var events = new CloseEvents("");
            var data = new MemoryStream();
            using (var engine = new LiteEngine(new EngineSettings { DataStream = data }))
            {
                engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
                engine.SimulateDataWriteFail = page => throw new IOException(Failure);
            }
            events.All.Should().ContainSingle(e => e.Message == Failure).Which.Log.Should().Be("lost");
        }

        /// <summary>A listener is application code. It may open the database again: every lock is given back by then.</summary>
        [Theory]
        [InlineData("direct")]
#if NET8_0_OR_GREATER
        [InlineData("shared")]
#endif
        [InlineData("shared-legacy")]
        public void Listener_can_open_the_database_and_may_throw(string kind)
        {
            if (NeedsOneFile(kind)) return; // 32-bit Windows
            using var file = new Database(null);
            var found = 0;
            using var events = new CloseEvents(file.Filename);
            events.Raised = () =>
            {
                NativeFileSync.SimulateErrno = null;
                using (var again = file.Open(kind)) found = again.GetCollection("rows").Count();
                throw new InvalidOperationException("a listener's own error");
            };
            var db = file.Open(kind);
            db.GetCollection("rows").Insert(Row(1));
            using (new SyncErrno(path => path == file.Filename ? EIO : 0))
            {
                var disposer = new Thread(db.Dispose);
                disposer.Start();
                disposer.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("neither Dispose nor the listener waits for the other");
            }
            events.All.Should().ContainSingle();
            found.Should().Be(2);
            file.VerifyRows(0, 1);
        }

        /// <summary>A database nobody disposed is closed after its finalizer: the failure is reported and ends nothing.</summary>
        [Fact]
        public void Abandoned_database_reports_from_its_cleanup_thread()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var free = false;
            events.Raised = () => free = OpensOnAnotherThread(file, "direct");
            using (new SyncErrno(path => path == file.Filename ? EIO : 0))
            {
                Abandon(file);
                var until = DateTime.UtcNow.AddSeconds(30);
                while ((events.All.Length == 0 || !free) && DateTime.UtcNow < until)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    Thread.Sleep(20);
                }
            }
            events.All.Should().ContainSingle().Which.Log.Should().Be("kept");
            free.Should().BeTrue("the host is released before the report");
            file.VerifyRows(0, 1);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Abandon(Database file)
        {
            var engine = new LiteEngine(file.Settings());
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
        }

        /// <summary>The checkpoint that ends one Shared call is an automatic one: the connection stays open (event 6).</summary>
        [Theory]
        [InlineData(false, 6)]
        [InlineData(true, 7)]
        public void Checkpoint_at_the_end_of_a_call_is_reported_as_automatic(bool final, int id)
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var settings = file.Settings();
            settings.BypassDirectHost = true;
            settings.CloseCheckpointPages = 1;
            var engine = new LiteEngine(settings);
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            engine.SimulateDataWriteFail = page => throw new IOException(Failure);
            engine.ReportClose(engine.Close(final: final), final);
            events.All.Should().ContainSingle().Which.Id.Should().Be(id);
            file.VerifyRows(0, 1);
        }

#if !NETFRAMEWORK
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
        [Fact]
        public void Coordinated_dispose_reports_the_failed_final_checkpoint_once()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var host = new CoordinatedEngine(file.Filename);
            host.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            host.HostForTests.Engine.SimulateDataWriteFail = page => throw new IOException(Failure);
            // Taken by Dispose around the close: a listener must not run under it.
            var free = false;
            events.Raised = () =>
            {
                var other = new Thread(host.Dispose);
                other.Start();
                free = other.Join(TimeSpan.FromSeconds(10));
            };
            host.Dispose();
            host.Dispose();
            var report = events.All.Should().ContainSingle().Subject;
            report.Id.Should().Be(7);
            report.Log.Should().Be("kept");
            free.Should().BeTrue("the lock of Dispose is free while the listener runs");
            file.VerifyRows(0, 1);
        }
#pragma warning restore LITEDB_EXPERIMENTAL_COORDINATOR
#endif

        /// <summary>Reports wait for the outermost scope; a page a running call still holds is no failure.</summary>
        [Fact]
        public void Reports_wait_for_the_outermost_scope_and_leave_out_a_busy_cache()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var settings = file.Settings();
            var busy = new PageCacheInUseException("busy");
            CloseReports.Add(settings, new Exception[] { busy, new AggregateException(busy) });
            events.All.Should().BeEmpty();
            using (CloseReports.Defer())
            {
                using (CloseReports.Defer())
                    CloseReports.Add(settings, new Exception[] { new AggregateException(busy, new AggregateException(new IOException("one"))), new IOException("two") });
                events.All.Should().BeEmpty("the outer scope still holds its lock");
            }
            events.All.Should().ContainSingle().Which.Message.Should().Be("one; two");
        }
    }
}
