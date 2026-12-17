#if NET8_0_OR_GREATER
using System;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// f-linger-nd: requests on connections with DurableCommits=false. A read request is adopted like a durable one once the
    /// WAL a non-durable writer left behind is recovered and checkpointed, and no tenure leaves its writer-turn request
    /// published after it ended: readers would yield, and sleep, to a writer that is gone (pacing window 100 ms). The guard reads
    /// the raw request word, so it does not depend on that expiry.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerNonDurableReuse_Tests : SharedLingerExclusiveFixture
    {
        public SharedLingerNonDurableReuse_Tests(ITestOutputHelper output) : base(output) { }

        private ConnectionString Requests(int linger, bool durable)
        {
            var connection = Connection(linger);
            connection.DurableCommits = durable;
            return connection;
        }

        // A non-durable writer whose tenure-end sync fails cannot complete the data file: the failed repair fences its
        // commits as uncertain (cache-only commits never advertise a durable version), so the WAL waits for the next
        // protected opener. Since Q1 (owner decision 2026-12-17) a healthy non-durable writer syncs and publishes its own
        // commits and its last close completes the data file (SharedOneFileOptOutRepair_Tests); the failed sync keeps
        // the state these tests start from.
        private void SeedNonDurable()
        {
            var failed = 0;
            NativeFileSync.SimulateErrno = path =>
            {
                if (path != Log) return 0;
                failed++;
                return 5; // EIO: a failed sync, not an unsupported one
            };
            try
            {
                using (var db = new LiteDatabase(Requests(0, durable: false)))
                    db.GetCollection("docs").Insert(Enumerable.Range(1, 50).Select(id => Row(id)));
            }
            finally { NativeFileSync.SimulateErrno = null; }
            failed.Should().BeGreaterThan(0, "the tenure-end repair attempted its sync");
            LogEmpty.Should().BeFalse("a non-durable last close leaves its fenced WAL to the next protected opener");
        }

        // The active bit of this process's raw writer-turn word decides: a stale request expires after 100 ms, so the
        // pacer alone (ShouldYieldToWriter) would pass without the fix whenever the test runs late (review r-linger-nd).
        // The pacer is asked as well: no reader of this participant may yield to a writer either.
        private static bool WriterTurnPublished(SharedMemoryReaderTable table) =>
            (table.Authority.Map.Load(table.Authority.Block + SharedMemoryLayout.RequestOffset) & 1) != 0 ||
            table.Reads.ShouldYieldToWriter(Environment.TickCount64);

        [OneFileFact]
        public void Non_durable_read_requests_are_adopted_after_the_first_request_completes_the_data_file()
        {
            SeedNonDurable();
            SharedEngine previous = null;
            SharedMemoryReaderTable table = null;
            for (var i = 0; i < 4; i++)
            {
                SharedEngine engine = null;
                var stages = IdleStages(() =>
                {
                    using var db = new LiteDatabase(Requests(Lingering, durable: false));
                    db.GetCollection("docs").FindById(1 + i)["value"].AsString.Should().Be("saved");
                    engine = Engine(db);
                    table = engine.MappedReaderTable;
                });
                if (i == 0)
                {
                    stages.Should().Contain("checkpointed", "the first request is the last writable leaver and completes the data file");
                    engine.Should().NotBeSameAs(previous);
                }
                else
                {
                    stages.Should().Equal(new[] { "skip:log-empty" });
                    engine.Should().BeSameAs(previous, "an opener with equal non-durable settings adopts the parked connection");
                }
                table.ParkedConnection.Should().BeSameAs(engine);
                LogEmpty.Should().BeTrue();
                previous = engine;
            }
            DataFileAlone().Should().HaveCount(50);
        }

        [OneFileFact]
        public void The_idle_checkpoint_tenure_leaves_no_writer_turn_published()
        {
            SeedNonDurable();
            SharedMemoryReaderTable table = null;
            var stages = IdleStages(() =>
            {
                using var db = new LiteDatabase(Requests(Lingering, durable: false));
                Docs(db).Should().HaveCount(50);
                table = Engine(db).MappedReaderTable;
            });
            stages.Should().Contain("reacquire").And.Contain("checkpointed");
            table.Idle.Should().BeTrue();
            WriterTurnPublished(table).Should().BeFalse("the idle step's tenure ended: no writer is waiting or working");
        }

        // Durable only: a non-durable write request keeps the recovery fence, so its participant does not linger.
        [OneFileFact]
        public void A_pinned_write_request_leaves_no_writer_turn_published()
        {
            Seed();
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Requests(Lingering, durable: true)))
            {
                db.GetCollection("docs").Insert(Row(2));
                table = Engine(db).MappedReaderTable;
            }
            table.Idle.Should().BeTrue();
            WriterTurnPublished(table).Should().BeFalse("the write request's tenure ended with its Dispose");
            LiteDatabase.ReleaseIdle(Filename);
            DocsNow().Should().Equal("1=saved", "2=saved");
        }
    }
}
#endif
