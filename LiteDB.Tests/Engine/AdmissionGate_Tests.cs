using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Every open and close of a process passes the admission lock. So nothing may run inside it that can wait for
    /// something else: no code of the application (trace and event listeners) and no call to a share that does not answer.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class AdmissionGate_Tests : IDisposable
    {
        // Only a failing test waits this long.
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-admission-gate-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        private string Canonical => DatabaseFileIdentity.CanonicalPath(Filename);

        public AdmissionGate_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            LiteDatabase.ReleaseAllIdle();
            Directory.Delete(_directory, true);
        }

        private LiteDatabase Open(string name, string options) => new LiteDatabase("Filename=" + Path.Combine(_directory, name) + ";" + options);

        private static void Put(ILiteDatabase db, int id) => db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = id });

        private static Task Run(Action action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        // A listener that hands every message to a thread of its own and waits for it, as one that stores them in LiteDB does.
        private sealed class Listener : TraceListener
        {
            internal string File;
            internal Action Store;
            internal bool? Stored;
            public override void Write(string message) { }
            public override void WriteLine(string message) { }
            public override void TraceEvent(TraceEventCache cache, string source, TraceEventType type, int id, string format, params object[] args)
            {
                if (args?.Contains(File) == true) Stored = Run(Store).Wait(Limit);
            }
        }

        // Before: the warning ran inside the lock, and the listener's open waited for the open that waited for the listener.
        [Theory]
        [InlineData("", false)]
        [InlineData("", true)]
        [InlineData("Connection=Shared", false)]
        [InlineData("Connection=Shared", true)]
        public void A_trace_listener_can_open_databases_during_the_opt_in_warning(string options, bool create)
        {
            options = "Admission=unsafe-shared-storage;" + options;
            if (!create) using (var seed = this.Open("test.db", "")) Put(seed, 1);
            var listener = new Listener { File = Canonical };
            listener.Store = () =>
            {
                using (var log = this.Open("log.db", "")) Put(log, 1);
                using (var same = this.Open("test.db", options)) Put(same, 2);
            };
            Trace.Listeners.Add(listener);
            try
            {
                using (AdmissionTestHooks.UnsupportedVolume(Canonical))
                using (var db = this.Open("test.db", options))
                {
                    listener.Stored.Should().BeTrue("the listener runs once, and nothing it needs is locked");
                    db.GetCollection("docs").Count().Should().Be(create ? 1 : 2);
                }
            }
            finally { Trace.Listeners.Remove(listener); }
        }

        // Before: the file was opened and classified inside the lock.
        [Theory]
        [InlineData("", false)]
        [InlineData("", true)]
        [InlineData("Connection=Shared", false)]
        [InlineData("Connection=Shared", true)]
        [InlineData("Connection=Shared;Shared One File=false", false)]
        public void A_share_that_does_not_answer_does_not_stop_other_databases(string options, bool create)
        {
            if (!create) using (var seed = this.Open("test.db", "")) Put(seed, 1);
            using var hanging = new ManualResetEventSlim();
            using var answer = new ManualResetEventSlim();
            var closing = this.Open("closing.db", "");
            var closingShared = this.Open("closing-shared.db", "Connection=Shared");
            Put(closing, 1);
            Put(closingShared, 1);
            // A missing file is classified by its directory before the path is fenced, and again after that.
            var remaining = create ? 2 : 1;
            void Hang() { if (--remaining > 0) AdmissionTestHooks.PauseNextClassification(Canonical, Hang); else { hanging.Set(); answer.Wait(); } }
            AdmissionTestHooks.PauseNextClassification(Canonical, Hang);
            var share = Run(() => { using var db = this.Open("test.db", options); Put(db, 2); });
            try
            {
                hanging.Wait(Limit).Should().BeTrue();
                var others = Run(() =>
                {
                    closing.Dispose();
                    closingShared.Dispose();
                    using (var db = this.Open("local.db", "")) Put(db, 1);
                    using (var db = this.Open("local.db", "Connection=Shared")) Put(db, 2);
                });
                others.Wait(Limit).Should().BeTrue("local databases do not wait for the share");
            }
            finally { answer.Set(); }
            share.Wait(Limit).Should().BeTrue();
            using var again = this.Open("test.db", options);
            again.GetCollection("docs").Count().Should().Be(create ? 1 : 2);
        }

        // The file is opened before the lock now, so what this process does to it in between must not leave the opener
        // with the old file, or refuse it.
        [Theory]
        [InlineData("rebuild")]
        [InlineData("close")]
        [InlineData("rebuild-and-close")]
        public void An_open_that_meets_a_rebuild_or_a_close_gets_the_file_at_the_path(string change)
        {
            var first = this.Open("test.db", "");
            Put(first, 1);
            using var opened = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            AdmissionTestHooks.PauseNextClassification(Canonical, () => { opened.Set(); go.Wait(); });
            var opener = Run(() => { using var db = this.Open("test.db", ""); db.GetCollection("docs").Count().Should().Be(2); Put(db, 3); });
            try
            {
                opened.Wait(Limit).Should().BeTrue();
                var changed = Run(() =>
                {
                    Put(first, 2);
                    if (change.StartsWith("rebuild")) first.Rebuild();
                    if (change.EndsWith("close")) first.Dispose();
                });
                changed.Wait(Limit).Should().BeTrue("the open holds no lock that a rebuild or a close needs");
            }
            finally { go.Set(); }
            opener.Wait(Limit).Should().BeTrue();
            first.Dispose();
            using var again = this.Open("test.db", "");
            again.GetCollection("docs").Count().Should().Be(3);
        }

        // The rebuilt file is at the path, the recovery marker is gone, and the connection's locks are not on the file yet.
        [Fact]
        public void An_open_during_the_last_step_of_a_rebuild_is_told_to_retry()
        {
            using (var seed = this.Open("test.db", "")) Put(seed, 1);
            var settings = new EngineSettings { Filename = Canonical };
            var candidate = Canonical + "-temp";
            File.Copy(Canonical, candidate);
            using var admission = NativeAdmission.Open(settings, false);
            using (var replacement = NativeAdmission.LockReplacement(settings, candidate))
            {
                File.Move(Canonical, Canonical + "-backup");
                File.Move(candidate, Canonical);
                replacement.Published = true;
                Action open = () => NativeAdmission.Open(settings.Clone(), false).Dispose();
                open.Should().Throw<IOException>().WithMessage("*busy; retry opening*");
            }
            NativeAdmission.Open(settings.Clone(), false).Dispose();
        }

        [Theory]
        [InlineData("")]
        [InlineData("Connection=Shared")]
        [InlineData("Connection=Shared;Shared One File=false")]
        public void Two_opens_of_one_new_file_create_one_database(string options)
        {
            using var classifying = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            using var bothOpen = new Barrier(2);
            AdmissionTestHooks.PauseNextClassification(Canonical, () => { classifying.Set(); go.Wait(); });
            void Create(int id)
            {
                using var db = this.Open("test.db", options);
                Put(db, id);
                bothOpen.SignalAndWait(Limit).Should().BeTrue();
                db.GetCollection("docs").Count().Should().Be(2);
            }
            var first = Run(() => Create(1));
            Task second;
            try
            {
                // An open that is refused never gets there (Shared under Unix Native AOT): fail with its own error.
                SpinWait.SpinUntil(() => classifying.IsSet || first.IsCompleted, Limit).Should().BeTrue();
                if (first.IsCompleted) first.GetAwaiter().GetResult();
                second = Run(() => Create(2));
            }
            finally { go.Set(); }
            Task.WaitAll(new[] { first, second }, Limit + Limit).Should().BeTrue();
        }

        // Two processes, or two connections, that create one database at the same moment.
        [Fact]
        public void A_file_created_while_its_path_is_resolved_is_not_taken_for_a_link()
        {
            var expected = Canonical;
            DatabaseFileIdentity.PathMissing = path => { if (path == Path.GetFullPath(Filename)) File.WriteAllBytes(path, new byte[0]); };
            try { DatabaseFileIdentity.CanonicalPath(Filename).Should().Be(expected); }
            finally { DatabaseFileIdentity.PathMissing = null; }
            File.Exists(Filename).Should().BeTrue();
            DatabaseFileIdentity.CanonicalPath(Filename).Should().Be(expected);
        }

#if !NETFRAMEWORK
        [Fact]
        public void A_link_to_a_missing_file_is_refused()
        {
            try { File.CreateSymbolicLink(Filename, Path.Combine(_directory, "missing.db")); }
            catch (IOException) when (DatabaseFileIdentity.Windows) { return; } // an account without the right to create links
            Action resolve = () => DatabaseFileIdentity.CanonicalPath(Filename);
            resolve.Should().Throw<IOException>().WithMessage("*unresolved*");
        }
#endif
    }
}
