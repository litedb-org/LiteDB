#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFileNotReadyOpen_Tests;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    // Not-Ready opens whose other party is a real process: a closer, a killed
    // holder, or a forked child. Kills made while this process has the files
    // open must not wait for Windows to grant exclusive access to them.
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileNotReadyProcess_Tests
    {
        // The final closer returns DMS before bootstrap, so another process can
        // no longer open between its retire and its DMS release: it waits on
        // bootstrap and then opens first, without meeting our DMS.
        [OneFileFact]
        public async Task Other_process_cannot_open_between_a_final_close_and_its_DMS_release()
        {
            using var files = new SharedOneFilePublicationFixture("secret");
            MvccProcess child = null;
            Task<string> next = null;
            var entered = false;
            try
            {
                await Task.Run(() =>
                {
                    var closer = Thread.CurrentThread;
                    using var engine = new SharedEngine(files.Settings);
                    using (var db = new LiteDatabase(engine, disposeOnClose: false)) db.GetCollection("docs").Update(Row(1, 11));
                    SharedMemoryFinalClose.FinalCloseStage = stage =>
                    {
                        if (stage != "slot-cleared" || Thread.CurrentThread != closer || child != null) return;
                        child = new MvccProcess("request-open-behind-close", files.Filename, "secret");
                        Task.Run(() => child.Expect("waiting")).GetAwaiter().GetResult();
                        // Any further line here would mean the child got past bootstrap
                        // while this closer still holds the retired map's DMS.
                        next = child.ReadLine(TimeSpan.FromSeconds(30));
                        entered = next.Wait(TimeSpan.FromMilliseconds(500));
                    };
                    try { engine.Dispose(); }
                    finally { SharedMemoryFinalClose.FinalCloseStage = null; }
                });
                child.Should().NotBeNull("the closer must reach its DMS release");
                entered.Should().BeFalse("bootstrap must exclude the opener until the closer returned DMS");
                (await next).Should().Be("opened:160", "the opener is first, so it never waits for shared DMS");
                await child.Finish();
            }
            finally { child?.Dispose(); }
            using var reopened = new SharedEngine(files.Settings);
            using var verify = new LiteDatabase(reopened, disposeOnClose: false);
            Verify(verify, 11);
        }

        // A closer killed after retiring frees bootstrap and DMS through the
        // kernel; the opener waiting on bootstrap recovers either way round.
        [OneFileFact]
        public async Task Open_waiting_on_a_closer_killed_after_retiring_recovers()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var child = new MvccProcess("one-file-final-cut", files.Filename, null, "final:slot-cleared");
            await child.Expect("ready");
            Control(files).Should().Be(0);
            var stages = new ConcurrentQueue<string>();
            using (var engine = OpenWithStages(files, stages, stage =>
                { if (stage == "bootstrap-wait") Task.Run(() => child.Kill(sharedFilesRemainOpen: true)).GetAwaiter().GetResult(); }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                stages.Should().Contain(new[] { "bootstrap-wait", "ready" });
                Verify(db, 11);
            }
        }

        [DllImport("libc", SetLastError = true)] private static extern int fork();
        [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int signal);
        [DllImport("libc", SetLastError = true)] private static extern int getpid();
        [DllImport("libc", SetLastError = true)] private static extern int waitpid(int pid, out int status, int options);

        // A child forked without exec shares every open file description of the
        // participant. Its locks are unlocked before close, so the child's copies
        // hold nothing: DMS, admission and the next Shared open are free at once.
        [OneFileFact]
        public void Child_forked_without_exec_keeps_no_lock_after_the_participant_closes()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && !RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return;
            var stop = RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? 17 : 19;
            using var files = new SharedOneFilePublicationFixture();
            // Bind the stubs before forking: the child runs nothing but kill.
            kill(getpid(), 0);
            var child = 0;
            try
            {
                using (var engine = new SharedEngine(files.Settings))
                using (var db = new LiteDatabase(engine, disposeOnClose: false))
                {
                    db.GetCollection("docs").Update(Row(1, 11));
                    child = fork();
                    if (child == 0) while (true) kill(getpid(), stop);
                }
                child.Should().BeGreaterThan(0);
                Control(files).Should().Be(0, "the parent's final close retired the map");
                using (var probe = new SharedRangeLocks(SharedMemoryAuthority.PathFor(files.Filename)))
                    probe.TryExclusiveDms().Should().BeTrue("the child's copy of the closed DMS description holds no lock");
                using (var direct = new LiteDatabase(new ConnectionString { Filename = files.Filename, Connection = ConnectionType.Direct }))
                    direct.GetCollection("docs").FindById(1)["value"].AsInt32.Should().Be(11);
                var stages = new ConcurrentQueue<string>();
                var open = Task.Run(() =>
                {
                    using var engine = OpenWithStages(files, stages, _ => { });
                    using var db = new LiteDatabase(engine, disposeOnClose: false);
                    Verify(db, 11);
                });
                open.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("a Shared open must not wait for the child");
                open.GetAwaiter().GetResult();
                stages.Should().NotContain("dms-share-wait");
            }
            finally { if (child > 0) { kill(child, 9); waitpid(child, out _, 0); } }
        }

        // A killed holder's kernel teardown releases DMS before its WRITE
        // descriptor. Two processes model that order: the DMS holder dies while
        // the opener waits, the WRITE holder only once the opener retries WRITE.
        [OneFileFact]
        public async Task Takeover_waits_for_WRITE_of_a_holder_whose_DMS_died_first()
        {
            using var files = new SharedOneFilePublicationFixture();
            Retire(files);
            var shm = SharedMemoryAuthority.PathFor(files.Filename);
            using var dms = new MvccProcess("request-dms-hold", shm, null);
            await dms.Expect("ready");
            using var write = new MvccProcess("request-write-hold", shm, null);
            await write.Expect("ready");
            var stages = new ConcurrentQueue<string>();
            var retried = false;
            await Task.Run(() =>
            {
                SharedRangeLocks.WriteRetry = () => { if (!retried) { retried = true; Task.Run(() => write.Kill(sharedFilesRemainOpen: true)).GetAwaiter().GetResult(); } };
                try
                {
                    using var engine = OpenWithStages(files, stages, stage =>
                        { if (stage == "dms-share-wait") Task.Run(() => dms.Kill(sharedFilesRemainOpen: true)).GetAwaiter().GetResult(); });
                    using var db = new LiteDatabase(engine, disposeOnClose: false);
                    Verify(db, 11);
                }
                finally { SharedRangeLocks.WriteRetry = null; }
            });
            retried.Should().BeTrue("the opener must meet the dying holder's WRITE");
            stages.Should().Contain(new[] { "dms-share-wait", "not-ready-wait", "ready" });
        }

        // The same order after a bootstrapper is killed: its mutex and DMS are
        // free (Linux does not report this mutex abandoned) while its WRITE
        // descriptor is still closing.
        [OneFileFact]
        public async Task Opener_after_a_killed_bootstrapper_waits_for_its_dying_WRITE()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var bootstrapper = new MvccProcess("one-file-bootstrap-cut", files.Filename, null, "odd"))
            {
                await bootstrapper.Expect("ready");
                await bootstrapper.Kill();
            }
            using var write = new MvccProcess("request-write-hold", SharedMemoryAuthority.PathFor(files.Filename), null);
            await write.Expect("ready");
            var retried = false;
            await Task.Run(() =>
            {
                SharedRangeLocks.WriteRetry = () => { if (!retried) { retried = true; Task.Run(() => write.Kill(sharedFilesRemainOpen: true)).GetAwaiter().GetResult(); } };
                try
                {
                    using var engine = new SharedEngine(files.Settings);
                    using var db = new LiteDatabase(engine, disposeOnClose: false);
                    Verify(db, 0);
                }
                finally { SharedRangeLocks.WriteRetry = null; }
            });
            retried.Should().BeTrue("the opener must meet the dying bootstrapper's WRITE");
        }
    }
}
#endif
