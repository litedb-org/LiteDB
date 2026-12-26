#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Review of #3174, M5: guards of the idle drain that no linger test noticed when they were removed one at a time.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerDrainGuards_Tests : SharedLingerDutyFixture
    {
        public override void Dispose()
        {
            SharedIdleTicker.TickerStage = null;
            SharedParticipantRegistry.AttachStage = null;
            SharedMemoryFinalClose.FinalCloseStage = null;
            base.Dispose();
        }

        private SharedMemoryReaderTable Request(string filename)
        {
            var connection = Connection(Lingering);
            connection.Filename = filename;
            using var db = new LiteDatabase(connection);
            db.GetCollection("docs").Upsert(Row(1));
            return Engine(db).MappedReaderTable;
        }

        // TryBeginInspection looks at an idle participant only, and TryRetain waits for a close that runs: at this
        // stage the map is gone already and native admission is still held.
        [OneFileFact]
        public void Opener_that_meets_a_running_drain_neither_inspects_it_nor_opens_beside_it()
        {
            var idle = Request(Filename);
            using var closing = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage != "admission-release") return;
                closing.Set();
                resume.Wait(TimeSpan.FromSeconds(20));
            };
            var inspected = false;
            var close = Task.Run(() => SharedParticipantRegistry.ReleaseIdle(Filename));
            Task<string[]> open;
            SharedMemoryReaderTable next = null;
            try
            {
                closing.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                SharedParticipantRegistry.AttachStage = stage => { if (stage == "inspecting") inspected = true; };
                open = Task.Run(() =>
                {
                    using var db = new LiteDatabase(Connection(Lingering));
                    next = Engine(db).MappedReaderTable;
                    return Docs(db);
                });
                open.Wait(TimeSpan.FromSeconds(1)).Should().BeFalse("this process still holds the closing participant's resources");
            }
            finally { resume.Set(); }
            open.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            open.Result.Should().Equal("1=saved");
            close.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            inspected.Should().BeFalse("a closing participant has nothing an opener may read");
            next.Should().NotBeSameAs(idle);
            idle.Closed.Should().BeTrue();
        }

        // EvictForCap compares the idle interval: the cap chose the oldest, which was used and went idle again since.
        [OneFileFact]
        public void Participant_used_after_the_cap_chose_it_stays_and_the_next_oldest_leaves()
        {
            var tables = new List<SharedMemoryReaderTable>();
            for (var i = 0; i < SharedIdleTicker.Cap; i++) tables.Add(Request(Path.Combine(_directory, "db" + i + ".db")));
            var used = 0;
            SharedIdleTicker.TickerStage = (stage, table) =>
            {
                if (stage != "cap" || !ReferenceEquals(table, tables[0]) || Interlocked.Exchange(ref used, 1) != 0) return;
                Request(Path.Combine(_directory, "db0.db")).Should().BeSameAs(table);
            };
            Request(Path.Combine(_directory, "db" + SharedIdleTicker.Cap + ".db"));
            used.Should().Be(1);
            tables[0].Idle.Should().BeTrue("it is the one used last");
            tables[1].Idle.Should().BeFalse();
            SharedIdleTicker.Count.Should().Be(SharedIdleTicker.Cap);
        }

        // SharedMemoryFinalClose: whoever held main died with it. The drain then neither opens nor retires anything;
        // the next opener validates the files.
        [OneFileFact]
        public void Drain_that_finds_main_abandoned_leaves_the_authority_to_the_next_opener()
        {
            var filename = Request(Filename).Settings.Filename; // canonical: the mutex is named after it
            Exception failure = null;
            this.DrainStops(() =>
            {
                var holder = new Thread(() =>
                {
                    try
                    {
                        // Not disposed and not released: the thread ends as the owner.
                        var main = SharedMutexFactory.Create(SharedMutexNameFactory.Create(filename, new EngineSettings().SharedMutexNameStrategy));
                        main.WaitOne(TimeSpan.FromSeconds(20)).Should().BeTrue();
                    }
                    catch (Exception error) { failure = error; }
                });
                holder.Start();
                holder.Join();
            });
            failure.Should().BeNull();
        }

        // The same for a writer that died between two of its mapped stores.
        [OneFileFact]
        public void Drain_that_finds_a_recovery_pending_leaves_the_authority_to_the_next_opener()
        {
            var map = Request(Filename).Authority.Map;
            this.DrainStops(() => map.Store(SharedMemoryLayout.RecoveryOwner, 1));
        }

        private void DrainStops(Action whenExclusive)
        {
            var stages = new List<string>();
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                lock (stages) stages.Add(stage);
                if (stage == "exclusive") whenExclusive();
            };
            SharedParticipantRegistry.ReleaseIdle(Filename).Should().BeTrue();
            SharedMemoryFinalClose.FinalCloseStage = null;
            stages.Should().Contain("exclusive").And.NotContain(new[] { "main", "write", "disabled", "retired" });
            using var db = new LiteDatabase(Connection(0));
            Docs(db).Should().Equal("1=saved");
        }
    }
}
#endif
