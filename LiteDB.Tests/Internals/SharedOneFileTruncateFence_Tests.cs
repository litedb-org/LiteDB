#if NET8_0_OR_GREATER
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// The lease scan that decides to empty the WAL next to attached processes runs only while the
    /// writer's structural fence is open. A reader admitted after an unfenced scan could publish a
    /// lease the decision never saw. Today a reader's cache of an earlier tenure also fails its
    /// identity check, so these tests pin the fence order itself: the parity of the fence word at
    /// every deciding scan, and a truncation that happens only when it was odd.
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileTruncateFence_Tests
    {
        private static BsonDocument Row(int id, int value) => SharedOneFileTruncateFixture.Row(id, value);

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Scan_that_decides_a_truncation_runs_under_the_open_fence(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var peer = await fixture.Child();
            db.GetCollection("docs").Update(Row(1, 5));
            var fences = Watch(engine, () =>
                fixture.Checkpoint(db).Should().Be("truncated", "the attempt scanned under its fence and found no lease"));
            fences.Should().NotBeEmpty("the truncation was decided by a fenced scan")
                .And.OnlyContain(odd => odd, "every deciding scan ran with the fence open");
            fixture.LogLength.Should().Be(fixture.EmptyLength);
            SharedOneFileTruncateFixture.Verify(db, 5);
            (await SharedOneFileTruncateFixture.Ask(peer, "read", "value:")).Should().Be("5");
        }

        [OneFileFact]
        public async Task Every_rescan_of_the_drain_runs_under_the_same_open_fence()
        {
            using var fixture = new SharedOneFileTruncateFixture();
            fixture.Drain = 30000;
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var reader = await fixture.Child();
            (await SharedOneFileTruncateFixture.Ask(reader, "hold", "holding:")).Should().Be("0");
            db.GetCollection("docs").Update(Row(1, 6));
            var waits = 0;
            fixture.Stage = stage =>
            {
                // Let the drain rescan a few times, then end the lease.
                if (stage != "drain-wait" || ++waits != 3) return;
                SharedOneFileTruncateFixture.Ask(reader, "release", "released:").GetAwaiter().GetResult().Should().Be("160");
            };
            List<bool> fences;
            try { fences = Watch(engine, () => fixture.Checkpoint(db).Should().Be("truncated")); }
            finally { fixture.Stage = null; }
            fences.Count.Should().BeGreaterThan(3, "the first scan and the drain's rescans");
            fences.Should().OnlyContain(odd => odd, "the fence stays open from the first scan to the deciding one");
            SharedOneFileTruncateFixture.Verify(db, 6);
            (await SharedOneFileTruncateFixture.Ask(reader, "read", "value:")).Should().Be("6");
        }

        /// <summary>The fence parity at each deciding scan of this thread while <paramref name="run"/> runs.</summary>
        private static List<bool> Watch(SharedEngine engine, System.Action run)
        {
            var map = engine.MappedReaderTable.Authority.Map;
            var fences = new List<bool>();
            SharedMemoryReaderTable.PublicationStage = stage =>
            {
                if (stage == "fenced-scan") fences.Add((map.Load(SharedMemoryLayout.Control + 8) & 1) == 1);
            };
            try { run(); }
            finally { SharedMemoryReaderTable.PublicationStage = null; }
            return fences;
        }
    }
}
#endif
