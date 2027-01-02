using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    // Who raises the report, and the closes that are not the plain Dispose of one connection.
    public partial class Issue3047FailedClose_Tests
    {
        /// <summary>
        /// The application may hold a lock of its own around Dispose that its listener takes too. So the listener runs on
        /// the disposing thread, never on a helper thread that Dispose waits for.
        /// </summary>
        [Theory]
        [InlineData("direct")]
        [InlineData("shared-legacy")]
        [InlineData("shared-legacy-reader")]
#if NET8_0_OR_GREATER
        [InlineData("shared")]
        [InlineData("shared-opted-out")]
        [InlineData("shared-reader")]
#endif
        public void Listener_may_take_a_lock_that_the_disposing_thread_holds(string kind)
        {
            if (NeedsOneFile(kind)) return; // 32-bit Windows
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var application = new object();
            Thread raisedOn = null;
            events.Raised = () => { lock (application) raisedOn = Thread.CurrentThread; };
            var db = kind == "shared-opted-out"
                ? OpenThatStaysPinned()
                : file.Open(kind.Replace("-reader", ""));
            var reader = (IBsonDataReader)null;
            // Too much for a result that is read ahead.
            var rows = kind.EndsWith("-reader") ? 200 : 1;
            db.GetCollection("rows").Insert(Enumerable.Range(1, rows).Select(Row));
            // Too little for the checkpoint at the end of a call.
            db.GetCollection("rows").Insert(Row(rows + 1));
            var disposer = new Thread(() =>
            {
                if (kind.EndsWith("-reader")) { reader = db.Execute("SELECT $ FROM rows"); reader.Read(); }
                lock (application) db.Dispose();
                lock (application) reader?.Dispose();
            }) { IsBackground = true };
            // Without durable commits the end of the writer's tenure syncs the log, on a thread of its own.
            using (new SyncErrno(path => path == file.Filename || (kind == "shared-opted-out" && path == file.Log) ? EIO : 0))
            {
                disposer.Start();
                disposer.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("the listener and Dispose do not wait for each other");
            }
            var report = events.All.Should().ContainSingle().Subject;
            report.Id.Should().Be(7);
            report.Message.Should().Contain("Device sync of", "it names the cause, not what followed from it");
            raisedOn.Should().BeSameAs(disposer);
            file.VerifyRows(Enumerable.Range(0, rows + 2).ToArray());

            LiteDatabase OpenThatStaysPinned()
            {
#if NET8_0_OR_GREATER
                return new LiteDatabase(OptedOutEngine(file));
#else
                throw new NotSupportedException();
#endif
            }
        }

        /// <summary>An interrupt that arrives during the close neither ends the listener's waits nor gets lost.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Interrupt_during_the_close_goes_to_the_caller_and_not_to_the_listener(bool among)
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            bool finished = false, kept = false;
            events.Raised = () => { Thread.Sleep(5); finished = true; };
            var disposer = new Thread(() =>
            {
                // The interrupt is one of the failures itself, or only pending while something else fails.
                if (among) CloseReports.Add(file.Settings(), new Exception[] { new ThreadInterruptedException() });
                else
                {
                    var engine = new LiteEngine(file.Settings());
                    engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
                    engine.SimulateDataWriteFail = page =>
                    {
                        Thread.CurrentThread.Interrupt();
                        throw new IOException(Failure);
                    };
                    engine.Dispose();
                }
                try { Thread.Sleep(5); }
                catch (ThreadInterruptedException) { kept = true; }
            });
            disposer.Start();
            disposer.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
            events.All.Should().ContainSingle();
            finished.Should().BeTrue("the listener's wait did not end");
            kept.Should().BeTrue("the caller still gets its interrupt");
        }

        /// <summary>
        /// A failed write stops the engine and the caller gets that error. The checkpoint of Dispose must then not run,
        /// so the log stays: the application hears of that too.
        /// </summary>
        [Theory]
        [InlineData("direct")]
#if NET8_0_OR_GREATER
        [InlineData("shared")]
#endif
        public void Dispose_after_an_earlier_failure_reports_that_the_log_is_still_needed(string kind)
        {
            if (NeedsOneFile(kind)) return; // 32-bit Windows
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = file.Open(kind);
            db.GetCollection("rows").Insert(Row(1));
            using (new SyncErrno(path => path == file.Log ? EIO : 0))
            {
                Action insert = () => db.GetCollection("rows").Insert(Row(2));
                insert.Should().Throw<IOException>();
            }
            events.All.Should().BeEmpty("the caller got the error, and the connection is still open");
            db.Dispose();
            db.Dispose();
            var report = events.All.Should().ContainSingle().Subject;
            report.Id.Should().Be(7);
            report.Log.Should().Be("kept");
            report.Type.Should().Be("LiteDB.FileSyncException", "the report names the earlier failure, not {0}", report.Message);
            // Whether the insert with the failed sync is there is not known to its caller either.
            file.VerifyAtLeast(0, 1);
        }

        /// <summary>Several Direct connections share one engine: the last Dispose closes it, and reports.</summary>
        [Fact]
        public void Last_of_several_direct_connections_reports()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var first = file.Open("direct");
            var last = file.Open("direct");
            first.GetCollection("rows").Insert(Row(1));
            using (new SyncErrno(path => path == file.Filename ? EIO : 0))
            {
                first.Dispose();
                events.All.Should().BeEmpty("the files stay open for the other connection");
                last.GetCollection("rows").Count().Should().Be(2);
                last.Dispose();
                first.Dispose();
            }
            events.All.Should().ContainSingle().Which.Log.Should().Be("kept");
            file.VerifyRows(0, 1);
        }

        /// <summary>A call of another thread still uses the page cache while Dispose closes the engine. Nothing failed.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Dispose_during_a_call_of_another_thread_reports_nothing(bool bypass)
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var settings = file.Settings();
            settings.BypassDirectHost = bypass;
            var engine = new LiteEngine(settings);
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            using var inside = new ManualResetEventSlim();
            using var leave = new ManualResetEventSlim();
            IEnumerable<BsonDocument> Rows()
            {
                yield return Row(2);
                inside.Set();
                leave.Wait(TimeSpan.FromSeconds(30));
                yield return Row(3);
            }
            Exception error = null;
            var writer = new Thread(() =>
            {
                try { engine.Insert("rows", Rows(), BsonAutoId.Int32); }
                catch (Exception ex) { error = ex; }
            });
            writer.Start();
            inside.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            var disposer = new Thread(engine.Dispose);
            disposer.Start();
            disposer.Join(TimeSpan.FromSeconds(1));
            leave.Set();
            writer.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
            disposer.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
            events.All.Should().BeEmpty();
            file.VerifyAtLeast(0, 1);
        }

        /// <summary>
        /// Two-file Shared has no close that its connections share: each Dispose tries its own final checkpoint, and each
        /// one that fails is reported.
        /// </summary>
        [Fact]
        public void Each_two_file_connection_reports_its_own_failed_checkpoint()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var first = file.Open("shared-legacy");
            var second = file.Open("shared-legacy");
            second.GetCollection("rows").Count().Should().Be(1);
            first.GetCollection("rows").Insert(Row(1));
            using (new SyncErrno(path => path == file.Filename || path == file.Log ? EIO : 0))
            {
                first.Dispose();
                events.All.Should().ContainSingle();
                second.Dispose();
            }
            events.All.Select(report => report.Id).Should().Equal(7, 7);
            events.All.Select(report => report.Log).Should().Equal("kept", "kept");
            file.VerifyRows(0, 1);
        }

        /// <summary>
        /// A writer thread of a two-file connection ended inside its transaction. The Dispose of that connection still has
        /// its engine: it rolls back and completes the checkpoint, so nothing is left to report.
        /// </summary>
        [Fact]
        public void Two_file_dispose_after_a_writer_that_ended_early_completes_the_checkpoint()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = file.Open("shared-legacy");
            var writer = new Thread(() =>
            {
                db.GetCollection("rows").Insert(Row(1));
                db.BeginTrans();
                db.GetCollection("rows").Insert(Row(2));
            });
            writer.Start();
            writer.Join();
            db.Dispose();
            events.All.Should().BeEmpty();
            File.Exists(file.Log).Should().BeFalse();
            file.VerifyDataFileAlone(0, 1);
        }

        /// <summary>The checkpoint that ends a Shared call fails: event 6, once, and the listener may use the database.</summary>
        [Fact]
        public void Shared_call_reports_its_own_failed_checkpoint_as_automatic()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var free = false;
            events.Raised = () => free = OpensOnAnotherThread(file, "shared-legacy");
            using (var db = file.Open("shared-legacy"))
            {
                using (new SyncErrno(path => path == file.Filename ? EIO : 0))
                    db.GetCollection("rows").Insert(Enumerable.Range(1, 400).Select(Row));
                events.All.Should().ContainSingle().Which.Id.Should().Be(6);
                free.Should().BeTrue("the call gave the mutex back first");
                db.GetCollection("rows").Count().Should().Be(401, "the insert is saved and the connection works");
            }
            events.All.Should().ContainSingle("the later close succeeds");
            file.VerifyRows(Enumerable.Range(0, 401).ToArray());
        }

        /// <summary>The last reader of an open Shared connection checkpoints: a failure there is an automatic one.</summary>
        [Fact]
        public void Reader_cleanup_of_an_open_connection_is_reported_as_automatic()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var settings = file.Settings();
            settings.SharedOneFile = false;
            using (var engine = new SharedEngine(settings))
            {
                // Too much for a result that is read ahead.
                engine.Insert("rows", Enumerable.Range(1, 200).Select(Row), BsonAutoId.Int32);
                var reader = engine.Query("rows", new Query());
                reader.Read().Should().BeTrue();
                // Beside the reader this stays in the log.
                engine.Insert("rows", new[] { Row(201) }, BsonAutoId.Int32);
                using (new SyncErrno(path => path == file.Filename ? EIO : 0)) reader.Dispose();
                events.All.Should().ContainSingle("{0}", engine.ReaderCleanupOutcomes).Which.Id.Should().Be(6);
                engine.Insert("rows", new[] { Row(202) }, BsonAutoId.Int32);
            }
            events.All.Should().ContainSingle("the later close succeeds");
            file.VerifyRows(Enumerable.Range(0, 203).ToArray());
        }

#if NET8_0_OR_GREATER
        /// <summary>The one file of a Shared database closes with its last user, which may be a reader.</summary>
        [OneFileFact]
        public void Reader_that_outlives_the_connection_reports_when_it_closes_the_files()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = file.Open("shared");
            // Too much for a result that is read ahead.
            db.GetCollection("rows").Insert(Enumerable.Range(1, 200).Select(Row));
            var reader = db.Execute("SELECT $ FROM rows");
            reader.Read().Should().BeTrue();
            var free = false;
            events.Raised = () => free = OpensOnAnotherThread(file, "shared");
            using (new SyncErrno(path => path == file.Filename ? EIO : 0))
            {
                db.Dispose();
                events.All.Should().BeEmpty("the reader still uses the files");
                reader.Dispose();
                reader.Dispose();
            }
            events.All.Should().ContainSingle().Which.Id.Should().Be(7);
            free.Should().BeTrue("the files are closed before the report");
            file.VerifyRows(Enumerable.Range(0, 201).ToArray());
        }

        /// <summary>Dispose cannot take the lock file, so it runs no checkpoint: the commits are in the log only.</summary>
        [Fact]
        public void Unusable_lock_file_is_reported()
        {
            if (OperatingSystem.IsWindows()) return;
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = file.Open("shared-legacy");
            db.GetCollection("rows").Insert(Row(1));
            var path = file.Filename + "-lock";
            File.SetUnixFileMode(path, UnixFileMode.None);
            try
            {
                if (CanOpen(path)) return; // The superuser ignores the mode.
                db.Dispose();
                db.Dispose();
            }
            finally { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            events.All.Should().ContainSingle().Which.Log.Should().Be("kept");
            file.VerifyRows(0, 1);
        }

        private static bool CanOpen(string path)
        {
            try { using (File.OpenRead(path)) return true; }
            catch (UnauthorizedAccessException) { return false; }
            // Past the rights already: the idle connection still holds it.
            catch (IOException) { return true; }
        }
#endif

        /// <summary>The unfinished file of a rebuild is no database of the application: the rebuild has its own result.</summary>
        [Fact]
        public void Close_of_a_rebuild_candidate_is_not_reported()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var settings = file.Settings();
            settings.RebuildCandidate = true;
            settings.BypassDirectHost = true;
            var engine = new LiteEngine(settings);
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            engine.SimulateDataWriteFail = page => throw new IOException(Failure);
            engine.Dispose();
            events.All.Should().BeEmpty();
            file.VerifyRows(0, 1);
        }

        /// <summary>A log that only existed in memory is lost exactly if it still had content.</summary>
        [Theory]
        [InlineData(false, "empty")]
        [InlineData(true, "lost")]
        public void Log_in_memory_is_lost_only_with_content(bool left, string log)
        {
            using var events = new CloseEvents("");
            var settings = new EngineSettings { DataStream = new MemoryStream() };
            CloseReports.Add(settings, new[] { new IOException(Failure) }, logLeft: left);
            events.All.Should().ContainSingle(e => e.Message == Failure).Which.Log.Should().Be(log);
        }

        /// <summary>CHECKPOINT = 0 leaves a log file by choice, but nobody chooses to lose a log that is only in memory (#3292).</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Log_in_memory_that_an_earlier_failure_left_is_reported(bool checkpointOff)
        {
            using var events = new CloseEvents("");
            var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            var db = new LiteDatabase(engine);
            if (checkpointOff) db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Row(1));
            var failure = "stopped " + Guid.NewGuid().ToString("N");
            engine.SimulateDataWriteFail = page => throw new IOException(failure);
            Action checkpoint = () => db.Checkpoint();
            checkpoint.Should().Throw<IOException>();
            db.Dispose();
            events.All.Should().ContainSingle(e => e.Message.Contains(failure)).Which.Log.Should().Be("lost");
        }

        /// <summary>The report itself must not fail on a log it cannot read.</summary>
        [Fact]
        public void Unreadable_log_is_reported_as_unknown()
        {
            using var events = new CloseEvents("");
            var settings = new EngineSettings { DataStream = new MemoryStream(), LogStream = new UnreadableLog() };
            CloseReports.Add(settings, new[] { new IOException(Failure) });
            events.All.Should().ContainSingle(e => e.Message == Failure).Which.Log.Should().Be("unknown");
        }

        private sealed class UnreadableLog : MemoryStream
        {
            public override long Length => throw new IOException("unreadable");
        }
    }
}
