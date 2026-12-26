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
        internal static long Control(SharedOneFilePublicationFixture files)
        {
            using var file = new FileStream(SharedMemoryAuthority.PathFor(files.Filename), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            file.Position = SharedMemoryLayout.Control;
            using var reader = new BinaryReader(file);
            return reader.ReadInt64();
        }

        internal static Guid Retire(SharedOneFilePublicationFixture files)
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

        internal static SharedEngine OpenWithStages(SharedOneFilePublicationFixture files, ConcurrentQueue<string> stages, Action<string> onStage)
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

        // The hook spends the whole budget before either wait: the takeover wait
        // must find no time left rather than start a budget of its own.
        [OneFileFact]
        public void One_deadline_covers_both_DMS_waits()
        {
            using var files = new SharedOneFilePublicationFixture();
            Retire(files);
            using var holder = new SharedRangeLocks(SharedMemoryAuthority.PathFor(files.Filename));
            holder.ShareDms(TimeSpan.FromSeconds(5));
            var stages = new ConcurrentQueue<string>();
            SharedOpenWait.TestLimit = TimeSpan.FromMilliseconds(200);
            try
            {
                Action open = () => { using var engine = OpenWithStages(files, stages, stage => { if (stage == "dms-share-wait") Thread.Sleep(300); }); };
                open.Should().Throw<LiteException>().WithMessage("*another process still holds the coordination lock (DMS) on*").Which.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
            }
            finally { SharedOpenWait.TestLimit = null; }
            stages.Should().Contain("not-ready-wait").And.NotContain("not-ready-retry");
            Control(files).Should().Be(0);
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
                    SharedOpenWait.TestLimit = TimeSpan.FromMilliseconds(300);
                    try { using var engine = OpenWithStages(files, stages, _ => { }); }
                    finally { SharedOpenWait.TestLimit = null; }
                });
                Func<Task> wait = () => open.WaitAsync(TimeSpan.FromSeconds(30));
                wait.Should().ThrowAsync<LiteException>().WithMessage("*another process still holds the coordination lock (DMS) on*").GetAwaiter().GetResult();
                stages.Count(stage => stage == "not-ready-retry").Should().BeGreaterThan(1, "the opener retries until its budget ends");
                Control(files).Should().Be(0);
            }
            using var reopened = new SharedEngine(files.Settings);
            using var db = new LiteDatabase(reopened, disposeOnClose: false);
            Verify(db, 11);
        }

        // Review finding 6 of #3146 (15 of #3132). Without a common bootstrap mutex (accounts, containers) two openers
        // meet at a map that is not Ready. Each kept shared DMS while it waited for exclusive DMS, so for the other one.
        [OneFileFact]
        public void Two_openers_without_a_common_bootstrap_do_not_wait_for_each_other_and_one_becomes_first()
        {
            using var files = new SharedOneFilePublicationFixture();
            var path = SharedMemoryAuthority.PathFor(files.Filename);
            for (var round = 0; round < 25; round++)
            {
                // Both must have waited at least once behind the last holder before it leaves.
                using var leaving = new SharedRangeLocks(path);
                leaving.TryShareDms().Should().BeTrue();
                using var both = new CountdownEvent(2);
                using var entered = new CountdownEvent(2);
                int ready = 0, alone = 0, firsts = 0;
                Action open = () =>
                {
                    using var locks = new SharedRangeLocks(path);
                    var waited = false;
                    var first = locks.EnterDms(() => Volatile.Read(ref ready) == 1, notReady =>
                    {
                        if (!waited) { notReady.Should().BeTrue(); waited = true; both.Signal(); }
                        Thread.Sleep(1);
                    });
                    if (first)
                    {
                        Interlocked.Increment(ref firsts);
                        Interlocked.Increment(ref alone).Should().Be(1);
                        Thread.Yield();
                        Interlocked.Decrement(ref alone);
                        Volatile.Write(ref ready, 1);
                        locks.DowngradeDms();
                    }
                    else Volatile.Read(ref alone).Should().Be(0);
                    // Stay until the other one is in: after the last one left, the next one is the first again.
                    entered.Signal();
                    entered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("nobody waits in a circle");
                };
                var openers = new[] { Task.Run(open), Task.Run(open) };
                both.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                leaving.Dispose();
                Task.WaitAll(openers, TimeSpan.FromSeconds(30)).Should().BeTrue("nobody waits in a circle");
                firsts.Should().Be(1);
            }
        }

        // The same with a real open: at every retry the other opener, which holds shared DMS as earlier builds do, can become first.
        [OneFileFact]
        public void An_opener_that_waits_leaves_the_way_to_another_one_free()
        {
            using var files = new SharedOneFilePublicationFixture();
            Retire(files);
            using var other = new SharedRangeLocks(SharedMemoryAuthority.PathFor(files.Filename));
            other.TryShareDms().Should().BeTrue();
            var stages = new ConcurrentQueue<string>();
            var retries = 0;
            using (var engine = OpenWithStages(files, stages, stage =>
            {
                if (stage != "not-ready-retry") return;
                retries++;
                if (retries == 1) other.TryExclusiveDms().Should().BeTrue("the waiting opener holds nothing");
                if (retries == 3) other.Dispose();
            }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false)) Verify(db, 11);
            retries.Should().Be(3, "it became first only after the other one had left");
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
                peerEnteredEarly = SpinWait.SpinUntil(() => peerStages.Contains("created"), TimeSpan.FromMilliseconds(300));
            };
            SharedMemoryAuthority first;
            try { first = SharedMemoryAuthority.Open(settings, admission.Identity, Validate); }
            finally { SharedMemoryAuthority.BootstrapStage = null; }
            using (first)
            {
                peerEnteredEarly.Should().BeFalse("bootstrap excludes a peer until the map is Ready");
                using var attached = peer.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                peerStages.Should().Contain(new[] { "bootstrap-wait", "dms-share-wait" }).And.NotContain("not-ready-wait").And.NotContain("odd");
                attached.Header.Authority.Should().Be(first.Header.Authority);
                attached.Slot.Should().NotBe(first.Slot);
                attached.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
            }
        }
    }
}
#endif
