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
    public class Issue3047FailedClose_Tests
    {
        private const int EIO = 5;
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
        [InlineData(null, 0, true)]
        [InlineData("secret", 0, true)]
        [InlineData(null, 0, false)]
        [InlineData("secret", 0, false)]
        [InlineData(null, 60000, true)]
        public void Shared_dispose_reports_the_failed_final_checkpoint_once(string password, int linger, bool oneFile)
        {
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
            if (linger == 0) report.Log.Should().Be("kept");
            report.Message.Should().Contain("Device sync of");
            new FileInfo(file.Log).Length.Should().BeGreaterThan(0);
            file.VerifyRows(0, 1);
        }

        /// <summary>Control: a close that did its work says nothing, also when it cut off a reader or a transaction.</summary>
        [Theory]
        [InlineData("direct")]
        [InlineData("direct-reader")]
        [InlineData("direct-transaction")]
        [InlineData("direct-readonly")]
        [InlineData("shared")]
        [InlineData("shared-reader")]
        [InlineData("shared-transaction")]
        [InlineData("shared-linger")]
        [InlineData("shared-legacy")]
        [InlineData("shared-legacy-reader")]
        public void Normal_close_reports_nothing(string kind)
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = kind == "direct-readonly" ? new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = true })
                : kind.StartsWith("direct") ? new LiteDatabase(new LiteEngine(file.Settings()))
                : file.OpenShared(kind == "shared-linger" ? 60000 : 0, !kind.Contains("legacy"));
            var rows = db.GetCollection("rows");
            if (kind != "direct-readonly") rows.Insert(Row(1));
            var reader = kind.EndsWith("reader") ? db.Execute("SELECT $ FROM rows") : null;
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
            else file.VerifyRows(0, 1);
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
        [InlineData("shared")]
        [InlineData("shared-legacy")]
        public void Listener_can_open_the_database_and_may_throw(string kind)
        {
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
            using (new SyncErrno(path => path == file.Filename ? EIO : 0))
            {
                Abandon(file);
                var until = DateTime.UtcNow.AddSeconds(30);
                while (events.All.Length == 0 && DateTime.UtcNow < until)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    Thread.Sleep(20);
                }
            }
            events.All.Should().ContainSingle().Which.Log.Should().Be("kept");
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

        /// <summary>An interrupt that ended a close step is not lost with the step's failure.</summary>
        [Fact]
        public void Interrupt_among_the_failures_goes_back_to_its_thread()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            CloseReports.Add(file.Settings(), new Exception[] { new ThreadInterruptedException() });
            events.All.Should().ContainSingle();
            Action wait = () => Thread.Sleep(1);
            wait.Should().Throw<ThreadInterruptedException>();
        }

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["text"] = new string((char)('a' + id), 6000) };

        private static IDisposable Fail(LiteEngine engine, Database file, string failure, Action hit)
        {
            var checkpointing = false;
            if (failure == "data-write")
            {
                engine.SimulateDataWriteFail = page => { hit(); throw new IOException(Failure); };
                return null;
            }
            engine.CheckpointStage = stage =>
            {
                checkpointing = true;
                if (stage != failure) return;
                hit();
                throw new IOException(Failure);
            };
            if (!failure.EndsWith("sync")) return null;
            var target = failure == "data-sync" ? file.Filename : file.Log;
            return new SyncErrno(path =>
            {
                if (!checkpointing || path != target) return 0;
                hit();
                return EIO;
            });
        }

        private sealed class Database : IDisposable
        {
            private readonly TempFile _file = new TempFile();
            private readonly string _password;

            /// <summary>One checkpointed row. Later inserts stay in the log until a close.</summary>
            internal Database(string password)
            {
                _password = password;
                using var db = new LiteDatabase(new LiteEngine(this.Settings()));
                db.GetCollection("rows").Insert(Row(0));
            }

            internal string Filename => _file.Filename;

            internal string Log => FileHelper.GetLogFile(_file.Filename);

            internal EngineSettings Settings() => new EngineSettings { Filename = this.Filename, Password = _password };

            internal LiteDatabase Open(string kind) => kind == "direct"
                ? new LiteDatabase(new LiteEngine(this.Settings())) : this.OpenShared(0, kind == "shared");

            internal LiteDatabase OpenShared(int linger, bool oneFile) => new LiteDatabase(new ConnectionString
            {
                Filename = this.Filename, Password = _password, Connection = ConnectionType.Shared,
                SharedLinger = linger, SharedOneFile = oneFile
            });

            /// <summary>Every row once: recovered from the log, and then from the data file alone.</summary>
            internal void VerifyRows(params int[] ids)
            {
                using (var db = new LiteDatabase(new LiteEngine(this.Settings())))
                {
                    Verify(db, ids);
                    db.Checkpoint();
                }
                File.Exists(this.Log).Should().BeFalse("the later close completed");
                this.VerifyDataFileAlone(ids);
            }

            internal void VerifyDataFileAlone(params int[] ids)
            {
                using var copy = new TempFile();
                File.Copy(this.Filename, copy.Filename, overwrite: true);
                using var db = new LiteDatabase(new ConnectionString { Filename = copy.Filename, Password = _password });
                Verify(db, ids);
            }

            private static void Verify(LiteDatabase db, int[] ids) =>
                db.GetCollection("rows").Query().OrderBy("_id").ToArray().Select(row => JsonSerializer.Serialize(row))
                    .Should().Equal(ids.Select(id => JsonSerializer.Serialize(Row(id))));

            public void Dispose()
            {
                if (File.Exists(this.Log)) File.Delete(this.Log);
                _file.Dispose();
            }
        }

        private sealed class SyncErrno : IDisposable
        {
            internal SyncErrno(Func<string, int> errno) => NativeFileSync.SimulateErrno = errno;

            public void Dispose() => NativeFileSync.SimulateErrno = null;
        }

        private sealed class Report
        {
            internal int Id;
            internal string Type, Message, Log;
        }

        /// <summary>Every report of a failed checkpoint or close of one file.</summary>
        private sealed class CloseEvents : EventListener
        {
            private readonly string _filename;
            private readonly List<Report> _reports = new List<Report>();
            internal Action Raised;

            internal CloseEvents(string filename) => _filename = filename;

            internal Report[] All { get { lock (_reports) return _reports.ToArray(); } }

            protected override void OnEventSourceCreated(EventSource source)
            {
                if (source.Name == "LiteDB.Shared") this.EnableEvents(source, EventLevel.Warning);
            }

            protected override void OnEventWritten(EventWrittenEventArgs e)
            {
                if (e.EventId != 1 && e.EventId != 6 && e.EventId != 7) return;
                if (e.Payload?[0] as string != _filename) return;
                lock (_reports)
                    _reports.Add(new Report
                    {
                        Id = e.EventId, Type = (string)e.Payload[1], Message = (string)e.Payload[2],
                        Log = e.EventId == 7 ? (string)e.Payload[3] : null
                    });
                this.Raised?.Invoke();
            }
        }
    }
}
