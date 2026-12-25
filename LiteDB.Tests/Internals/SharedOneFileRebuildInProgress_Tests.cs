#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    /// <summary>
    /// Review of #3174: an open that met the guard of a rebuild which another thread or process was just installing
    /// was told that the rebuild is incomplete and that a database must be restored. The guard of a rebuild that
    /// runs goes away by itself: the open waits for it. A guard that was left behind still refuses.
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public sealed class SharedOneFileRebuildInProgress_Tests
    {
        public enum Opener { Shared, SharedReadOnly, Direct, LegacyShared }

        [OneFileTheory]
        [InlineData(Opener.Shared, "after-source-backup")]
        [InlineData(Opener.Shared, "after-temp-install")]
        [InlineData(Opener.SharedReadOnly, "after-source-backup")]
        [InlineData(Opener.SharedReadOnly, "after-temp-install")]
        [InlineData(Opener.Direct, "after-temp-install")]
        [InlineData(Opener.LegacyShared, "after-temp-install")]
        public void An_open_waits_for_a_rebuild_of_this_process(Opener kind, string stage)
        {
            using var files = new SharedOneFilePublicationFixture();
            using var reached = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            Exception failure = null;
            var rebuild = Start(() =>
            {
                using var db = Open(files, kind == Opener.SharedReadOnly ? Opener.Shared : kind);
                db.Rebuild();
            }, error => { failure = error; reached.Set(); });
            RebuildService.SimulateInstallFailure = at =>
            {
                if (at != stage || Thread.CurrentThread != rebuild) return;
                reached.Set();
                go.Wait(TimeSpan.FromSeconds(30));
            };
            try
            {
                rebuild.Start();
                reached.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                failure.Should().BeNull("the rebuild reached the stage");
                File.Exists(RebuildRecovery.GetMarkerFilename(files.Filename)).Should().BeTrue();

                OpensAfter(files, kind, go.Set);
                rebuild.Join(TimeSpan.FromSeconds(20)).Should().BeTrue();
                failure.Should().BeNull();
            }
            finally
            {
                go.Set();
                RebuildService.SimulateInstallFailure = null;
            }
        }

        [OneFileTheory]
        [InlineData(Opener.Shared)]
        [InlineData(Opener.SharedReadOnly)]
        public async Task An_open_waits_for_a_rebuild_of_another_process_that_stays_attached(Opener kind)
        {
            using var files = new SharedOneFilePublicationFixture();
            using var child = new MvccProcess("one-file-maintenance-pause", files.Filename, null, "install:after-temp-install");
            await child.Expect("ready");
            File.Exists(RebuildRecovery.GetMarkerFilename(files.Filename)).Should().BeTrue();

            OpensAfter(files, kind, () => child.Send("go on"), row: 11);

            await child.Expect("rebuilt");
            await child.Finish(release: true);
        }

        // Longer than an open waits for the fence: busy, never "restore a complete database".
        [OneFileFact]
        public async Task A_rebuild_that_takes_longer_than_an_open_waits_is_busy()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var child = new MvccProcess("one-file-maintenance-pause", files.Filename, null, "install:after-temp-install");
            await child.Expect("ready");

            var wait = NativeAdmission.PathTimeout;
            NativeAdmission.PathTimeout = TimeSpan.FromMilliseconds(500);
            try
            {
                foreach (var kind in new[] { Opener.Shared, Opener.SharedReadOnly, Opener.Direct })
                {
                    Action open = () => { using var db = Open(files, kind); };
                    open.Should().Throw<IOException>().WithMessage("*busy; retry opening*");
                }
            }
            finally { NativeAdmission.PathTimeout = wait; }

            child.Send("go on");
            await child.Expect("rebuilt");
            await child.Finish(release: true);
            using var after = Open(files, Opener.Shared);
            Verify(after, 11);
        }

        private static void OpensAfter(SharedOneFilePublicationFixture files, Opener kind, Action finish, int row = 0)
        {
            Exception refused = null;
            var opener = Start(() =>
            {
                using var db = Open(files, kind);
                Verify(db, row);
            }, error => refused = error);
            opener.Start();
            SpinWait.SpinUntil(() => !opener.IsAlive || opener.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(4));
            finish();
            opener.Join(TimeSpan.FromSeconds(20)).Should().BeTrue();
            refused.Should().BeNull("nothing is wrong with the database, it is being rebuilt");
        }

        private static Thread Start(Action action, Action<Exception> failed) => new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failed(error); }
        }) { IsBackground = true };

        private static LiteDatabase Open(SharedOneFilePublicationFixture files, Opener kind) => new LiteDatabase(new ConnectionString
        {
            Filename = files.Filename, SharedLinger = 0, ReadOnly = kind == Opener.SharedReadOnly, SharedOneFile = kind != Opener.LegacyShared,
            Connection = kind == Opener.Direct ? ConnectionType.Direct : ConnectionType.Shared
        });
    }
}
#endif
