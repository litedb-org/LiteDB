#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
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
    // An opener that meets a retired or never-Ready map while another descriptor
    // still holds DMS must wait for that holder, then open as the sole participant.
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileNotReadyOpen_Tests
    {
        private static long Control(SharedOneFilePublicationFixture files)
        {
            using var file = new FileStream(SharedMemoryAuthority.PathFor(files.Filename), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            file.Position = SharedMemoryLayout.Control;
            using var reader = new BinaryReader(file);
            return reader.ReadInt64();
        }

        private static Guid Retire(SharedOneFilePublicationFixture files)
        {
            Guid authority;
            using (var engine = new SharedEngine(files.Settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                authority = engine.MappedReaderTable.Authority.Header.Authority;
                db.GetCollection("docs").Update(Row(1, 11));
            }
            Control(files).Should().Be(0, "the last participant retires the map");
            return authority;
        }

        private static SharedEngine OpenWithStages(SharedOneFilePublicationFixture files, ConcurrentQueue<string> stages, Action<string> onStage)
        {
            SharedMemoryAuthority.BootstrapStage = stage => { stages.Enqueue(stage); onStage(stage); };
            try { return new SharedEngine(files.Settings); }
            finally { SharedMemoryAuthority.BootstrapStage = null; }
        }

        // The fuzz failure: a process forked while the closer's descriptors were
        // open keeps its exclusive DMS until exec, past the closer's Dispose.
        [OneFileFact]
        public void Open_after_close_waits_for_a_descriptor_that_outlived_the_closer()
        {
            using var files = new SharedOneFilePublicationFixture("secret");
            var authority = Retire(files);
            var inherited = new SharedRangeLocks(SharedMemoryAuthority.PathFor(files.Filename));
            inherited.TryExclusiveDms().Should().BeTrue();
            var stages = new ConcurrentQueue<string>();
            using (var engine = OpenWithStages(files, stages, stage => { if (stage == "dms-share-wait") inherited.Dispose(); }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                stages.Should().Contain(new[] { "dms-share-wait", "not-ready-wait", "before-storage", "ready" });
                engine.MappedReaderTable.Authority.Header.Authority.Should().Be(authority);
                Verify(db, 11);
            }
            inherited.Dispose();
        }

        // A non-participant that holds shared DMS on a retired map, e.g. a
        // writer requester, leaves while the opener waits.
        [OneFileFact]
        public void Open_takes_over_a_retired_map_once_a_shared_dms_holder_leaves()
        {
            using var files = new SharedOneFilePublicationFixture();
            var authority = Retire(files);
            var holder = new SharedRangeLocks(SharedMemoryAuthority.PathFor(files.Filename));
            holder.ShareDms(TimeSpan.FromSeconds(5));
            var stages = new ConcurrentQueue<string>();
            using (var engine = OpenWithStages(files, stages, stage => { if (stage == "not-ready-wait") holder.Dispose(); }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                stages.Should().Contain(new[] { "dms-share-wait", "not-ready-wait", "ready" });
                engine.MappedReaderTable.Authority.Header.Authority.Should().Be(authority);
                Verify(db, 11);
            }
            holder.Dispose();
        }

        // A map that was never Ready and has no length: a bootstrapper failed
        // before sizing it while a process it forked kept its exclusive DMS.
        [OneFileFact]
        public void Open_takes_over_an_empty_map_once_its_holder_leaves()
        {
            using var files = new SharedOneFilePublicationFixture();
            var holder = new SharedRangeLocks(SharedMemoryAuthority.PathFor(files.Filename));
            new FileInfo(SharedMemoryAuthority.PathFor(files.Filename)).Length.Should().Be(0);
            holder.TryExclusiveDms().Should().BeTrue();
            var stages = new ConcurrentQueue<string>();
            using (var engine = OpenWithStages(files, stages, stage => { if (stage == "dms-share-wait") holder.Dispose(); }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                stages.Should().Contain(new[] { "dms-share-wait", "not-ready-wait", "mapped", "ready" });
                Verify(db, 0);
            }
            holder.Dispose();
        }

        // The holder leaves after the opener's first failed attempt to take over.
        [OneFileFact]
        public void Open_takes_over_when_a_shared_holder_leaves_during_the_wait()
        {
            using var files = new SharedOneFilePublicationFixture();
            var authority = Retire(files);
            var holder = new SharedRangeLocks(SharedMemoryAuthority.PathFor(files.Filename));
            holder.ShareDms(TimeSpan.FromSeconds(5));
            var stages = new ConcurrentQueue<string>();
            using (var engine = OpenWithStages(files, stages, stage => { if (stage == "not-ready-retry") holder.Dispose(); }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                stages.Should().Contain(new[] { "not-ready-wait", "not-ready-retry", "ready" });
                engine.MappedReaderTable.Authority.Header.Authority.Should().Be(authority);
                Verify(db, 11);
            }
            holder.Dispose();
        }

        [OneFileFact]
        public void Open_behind_a_holder_that_stays_fails_after_its_budget_and_changes_nothing()
        {
            using var files = new SharedOneFilePublicationFixture();
            Retire(files);
            using (var holder = new SharedRangeLocks(SharedMemoryAuthority.PathFor(files.Filename)))
            {
                holder.ShareDms(TimeSpan.FromSeconds(5));
                var stages = new ConcurrentQueue<string>();
                var open = Task.Run(() =>
                {
                    SharedMemoryAuthority.NotReadyWait = TimeSpan.FromMilliseconds(300);
                    try { using var engine = OpenWithStages(files, stages, _ => { }); }
                    finally { SharedMemoryAuthority.NotReadyWait = null; }
                });
                Func<Task> wait = () => open.WaitAsync(TimeSpan.FromSeconds(30));
                wait.Should().ThrowAsync<IOException>().WithMessage("Live Shared authority is not Ready.").GetAwaiter().GetResult();
                stages.Count(stage => stage == "not-ready-retry").Should().BeGreaterThan(1, "the opener retries until its budget ends");
                Control(files).Should().Be(0);
            }
            using var reopened = new SharedEngine(files.Settings);
            using var db = new LiteDatabase(reopened, disposeOnClose: false);
            Verify(db, 11);
        }

        // Another process opens between the final close releasing bootstrap and
        // its authority returning DMS.
        [OneFileFact]
        public async Task Other_process_opening_behind_a_final_close_attaches_after_it()
        {
            using var files = new SharedOneFilePublicationFixture("secret");
            MvccProcess child = null;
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
                        Task.Run(() => child.Expect("sharing")).GetAwaiter().GetResult();
                    };
                    try { engine.Dispose(); }
                    finally { SharedMemoryFinalClose.FinalCloseStage = null; }
                });
                child.Should().NotBeNull("the closer must reach its DMS release");
                (await child.ReadLine(TimeSpan.FromSeconds(20))).Should().Be("opened:160");
                await child.Finish();
            }
            finally { child?.Dispose(); }
            using var reopened = new SharedEngine(files.Settings);
            using var verify = new LiteDatabase(reopened, disposeOnClose: false);
            Verify(verify, 11);
        }

        // A closer that dies after retiring releases DMS through the kernel.
        [OneFileFact]
        public async Task Open_waiting_behind_a_closer_that_dies_after_retiring_recovers()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var child = new MvccProcess("one-file-final-cut", files.Filename, null, "final:slot-cleared");
            await child.Expect("ready");
            Control(files).Should().Be(0);
            var stages = new ConcurrentQueue<string>();
            using (var engine = OpenWithStages(files, stages, stage =>
                { if (stage == "dms-share-wait") Task.Run(() => child.Kill()).GetAwaiter().GetResult(); }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                stages.Should().Contain(new[] { "dms-share-wait", "not-ready-wait", "ready" });
                Verify(db, 11);
            }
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
                SharedRangeLocks.WriteRetry = () => { if (!retried) { retried = true; Task.Run(() => write.Kill()).GetAwaiter().GetResult(); } };
                try
                {
                    using var engine = OpenWithStages(files, stages, stage =>
                        { if (stage == "dms-share-wait") Task.Run(() => dms.Kill()).GetAwaiter().GetResult(); });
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
                SharedRangeLocks.WriteRetry = () => { if (!retried) { retried = true; Task.Run(() => write.Kill()).GetAwaiter().GetResult(); } };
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

        // Bootstrap excludes openers until the map is Ready: a peer never sees a
        // bootstrapper's not-Ready map and never takes it over.
        [OneFileFact]
        public void Open_behind_a_bootstrapper_attaches_to_its_ready_map()
        {
            using var files = new SharedOneFilePublicationFixture();
            var settings = files.Settings;
            settings.SharedMode = true;
            using var admission = NativeAdmission.Open(settings, true);
            void Validate()
            {
                using var main = SharedMutexFactory.Create(SharedMutexNameFactory.Create(settings.Filename, settings.SharedMutexNameStrategy));
                try { main.WaitOne(); } catch (AbandonedMutexException) { }
                try
                {
                    var core = settings.Clone();
                    core.SharedAdmission = admission;
                    using var engine = new LiteEngine(core);
                }
                finally { main.ReleaseMutex(); }
            }
            var peerStages = new ConcurrentQueue<string>();
            Task<SharedMemoryAuthority> peer = null;
            var peerEnteredEarly = false;
            SharedMemoryAuthority.BootstrapStage = stage =>
            {
                if (stage != "odd" || peer != null) return;
                peer = Task.Run(() =>
                {
                    SharedMemoryAuthority.BootstrapStage = peerStages.Enqueue;
                    try { return SharedMemoryAuthority.Open(settings, admission.Identity, Validate); }
                    finally { SharedMemoryAuthority.BootstrapStage = null; }
                });
                peerEnteredEarly = SpinWait.SpinUntil(() => !peerStages.IsEmpty, TimeSpan.FromMilliseconds(300));
            };
            SharedMemoryAuthority first;
            try { first = SharedMemoryAuthority.Open(settings, admission.Identity, Validate); }
            finally { SharedMemoryAuthority.BootstrapStage = null; }
            using (first)
            {
                peerEnteredEarly.Should().BeFalse("bootstrap excludes a peer until the map is Ready");
                using var attached = peer.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                peerStages.Should().Contain("dms-share-wait").And.NotContain("not-ready-wait").And.NotContain("odd");
                attached.Header.Authority.Should().Be(first.Header.Authority);
                attached.Slot.Should().NotBe(first.Slot);
                attached.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
            }
        }
    }
}
#endif
