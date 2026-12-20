#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// B1-14-1 with Shared linger: an idle participant holds no reader, tenure or core and never
    /// opens storage once its files changed, so it gives up its coordination binding while idle
    /// (another process may coordinate through a replaced -shm, see SharedLingerReuseValidation_Tests).
    /// It must bind again before it is used: while a process on another coordination file is live,
    /// reusing it is refused.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerCoordinationBinding_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-linger-binding-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public SharedLingerCoordinationBinding_Tests()
        {
            Directory.CreateDirectory(_directory);
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = this.Filename }));
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
        }

        private EngineSettings Lingering => new EngineSettings { Filename = this.Filename, SharedOneFile = true, SharedLinger = 60000 };

        private static int[] Rows(SharedEngine engine) =>
            engine.Query("docs", new Query()).ToEnumerable().Select(d => d["_id"].AsInt32).OrderBy(id => id).ToArray();

        [OneFileFact]
        public async Task Idle_participant_yields_its_binding_and_binds_again_before_reuse()
        {
            using (var engine = new SharedEngine(this.Lingering)) Rows(engine).Should().Equal(1);
            // Idle now (linger). A process reaching another -shm is not blocked by an idle participant.
            using (var other = new MvccProcess("split-shm-hold", this.Filename, null, "split"))
            {
                (await other.ReadLine(TimeSpan.FromSeconds(30))).Should().Be("opened 1");
                Action reuse = () => { using var engine = new SharedEngine(this.Lingering); Rows(engine); };
                reuse.Should().Throw<Exception>().Where(e => Messages(e).Contains("coordination split"),
                    "reusing the idle participant binds again, and the other coordination file is live");
                other.Send("continue");
                await other.Expect("done");
                await other.Finish();
            }
            // The other process left: the idle participant (or a fresh one) binds and serves again.
            using (var engine = new SharedEngine(this.Lingering)) Rows(engine).Should().Equal(1);
            LiteDatabase.ReleaseAllIdle();
            using var cold = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = this.Filename }));
            cold.GetCollection("docs").Count().Should().Be(1);
        }

        /// <summary>
        /// The idle participant's drain finishes WAL content a peer left next to it (its content words
        /// moved). That opens storage, so it binds first: while a process on another coordination
        /// file is live, the drain must leave the WAL alone instead of checkpointing under that
        /// process's readers.
        /// </summary>
        /// <remarks>
        /// The ticker drains an idle participant at its first tick (20 ms) after the content words
        /// moved, and that drain binds and opens storage. Left running, it races the split process:
        /// it either finishes before that process opens (the drain below then has nothing left to
        /// check) or still holds the binding when it opens (the split process is then refused, as
        /// it must be). The ticker is held at this participant's evaluation until the drain below
        /// has run, so that drain is the only one, and it runs while the split process is live.
        /// </remarks>
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Idle_drain_does_not_open_storage_while_another_coordination_file_is_live(bool otherWrites)
        {
            SharedMemoryReaderTable table;
            using (var engine = new SharedEngine(this.Lingering))
            {
                Rows(engine).Should().Equal(1);
                table = engine.MappedReaderTable;
            }
            table.Idle.Should().BeTrue("a clean read request lingers");
            using var hold = new SharedLingerTickHold(table);
            // A peer on the same -shm commits next to the idle participant: its content words move,
            // so the idle drain will open storage. (The process below recovers that WAL itself.)
            await MvccProcess.Run("one-file-linger-change", this.Filename, null);
            var log = FileHelper.GetLogFile(this.Filename);
            long before;
            // otherWrites: it commits row 3 under its reader (files change: the stamp alone keeps the drain
            // off storage). Otherwise it only reads, the files keep the peer's content, and the drain's
            // final close must bind before it opens storage.
            using (var other = new MvccProcess("split-shm-hold-reader", this.Filename, null, "split", testingHook: otherWrites ? "insert" : "read"))
            {
                (await other.ReadLine(TimeSpan.FromSeconds(30))).Should().Be("reading 1");
                if (otherWrites) File.Exists(log).Should().BeTrue("row 3 is in the WAL under the other process's reader");
                var existed = File.Exists(log);
                before = existed ? new FileInfo(log).Length : -1;
                table.Idle.Should().BeTrue("the held ticker has not drained it");
                // Drain now: content moved, so it would open storage and checkpoint.
                var stages = new System.Collections.Concurrent.ConcurrentQueue<string>();
                SharedMemoryFinalClose.FinalCloseStage = stages.Enqueue;
                try { LiteDatabase.ReleaseAllIdle(); }
                finally { SharedMemoryFinalClose.FinalCloseStage = null; }
                table.Closed.Should().BeTrue("this drain closed the idle participant");
                hold.Release();
                stages.Should().NotContain("opened", "an idle drain opens no storage next to another coordination file");
                File.Exists(log).Should().Be(existed, "the drain must not checkpoint while the other coordination file is live");
                (existed ? new FileInfo(log).Length : -1).Should().Be(before);
                other.Send("continue");
                await other.Expect("done");
                await other.Finish();
            }
            using var cold = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = this.Filename }));
            cold.GetCollection("docs").FindById(1)["value"].AsString.Should().Be("changed");
            cold.GetCollection("docs").Query().ToEnumerable().Select(d => d["_id"].AsInt32).OrderBy(id => id)
                .Should().Equal(otherWrites ? new[] { 1, 3 } : new[] { 1 });
        }

        private static string Messages(Exception error)
        {
            var text = "";
            for (var current = error; current != null; current = current.InnerException) text += current.Message + " | ";
            return text;
        }

        public void Dispose()
        {
            LiteDatabase.ReleaseAllIdle();
            try { Directory.Delete(_directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
#endif
