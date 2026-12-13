#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// Each comparison of the idle stamp, at each place it is applied (reuse in Attach, and the
    /// drain), on its own. Field tests change exactly one field of the probe the validation sees;
    /// the remaining tests change the real files or the mapped content words.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerStampComponents_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-linger-stamp-" + Guid.NewGuid().ToString("N"));
        private readonly ConcurrentQueue<string> _stages = new ConcurrentQueue<string>();
        private string Filename => Path.Combine(_directory, "test.db");

        private readonly ITestOutputHelper _output;

        public SharedLingerStampComponents_Tests(ITestOutputHelper output)
        {
            _output = output;
            Directory.CreateDirectory(_directory);
            SharedMemoryFinalClose.FinalCloseStage = _stages.Enqueue;
        }

        private static SharedEngine Engine(LiteDatabase db) => (SharedEngine)typeof(LiteDatabase)
            .GetField("_engine", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(db);

        private ConnectionString Connection(int linger) => new ConnectionString
        { Filename = Filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = linger };

        private static string[] Docs(LiteDatabase db) => db.GetCollection("docs").FindAll()
            .Select(doc => doc["_id"].AsInt32 + "=" + doc["value"].AsString).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        /// <summary>Row 1 with a payload that puts data pages beyond the first 16 KiB; then an idle read.</summary>
        private SharedMemoryReaderTable SeedAndLinger()
        {
            using (var db = new LiteDatabase(Connection(0)))
            {
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "saved" });
                db.GetCollection("payload").Insert(new BsonDocument { ["_id"] = 1, ["data"] = new string('p', 20000) });
            }
            new FileInfo(Filename).Length.Should().BeGreaterThan(2 * 8192);
            using var reader = new LiteDatabase(Connection(60000));
            Docs(reader).Should().Equal("1=saved");
            var table = Engine(reader).MappedReaderTable;
            while (_stages.TryDequeue(out _)) { }
            return table;
        }

        [OneFileFact]
        public void Write_beyond_the_header_that_keeps_size_and_restores_mtime_is_not_reused()
        {
            var table = SeedAndLinger();
            var modified = File.GetLastWriteTimeUtc(Filename);
            // Coarse change-time clocks tick every few milliseconds; step past the stamp's tick.
            Thread.Sleep(50);
            using (var stream = new FileStream(Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                var at = stream.Length - 1;
                stream.Position = at;
                var value = stream.ReadByte();
                stream.Position = at;
                stream.WriteByte((byte)value);
                stream.Flush(true);
            }
            File.SetLastWriteTimeUtc(Filename, modified);
            using var db = new LiteDatabase(Connection(60000));
            Engine(db).MappedReaderTable.Should().NotBeSameAs(table, "only the change time records this write");
            Docs(db).Should().Equal("1=saved");
        }

        public static TheoryData<string> Fields => new TheoryData<string> { "log", "data", "shm", "length", "modified", "changed", "header" };

        private static void Alter(SharedIdleStamp.Probe probe, string field)
        {
            switch (field)
            {
                case "log": probe.LogEmpty = false; break;
                case "data": probe.Data += "-other"; break;
                case "shm": probe.Shm += "-other"; break;
                case "length": probe.Length++; break;
                case "modified": probe.Modified = probe.Modified.AddTicks(1); break;
                case "changed": probe.Changed += "-other"; break;
                case "header":
                    var header = (byte[])probe.Header.Clone();
                    header[109] ^= 0xFF; // first WAL-salt byte of a plain header page
                    probe.Header = header;
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(field));
            }
        }

        private static void CopyFiles(SharedIdleStamp.Probe from, SharedIdleStamp.Probe to)
        {
            to.LogEmpty = from.LogEmpty;
            to.Data = from.Data;
            to.Shm = from.Shm;
            to.Length = from.Length;
            to.Modified = from.Modified;
            to.Changed = from.Changed;
            to.Header = from.Header;
        }

        /// <summary>The probe recorded at idle entry, and a hook that shows it again to every validation.</summary>
        private SharedIdleStamp.Probe CaptureThenReplay()
        {
            var captured = new SharedIdleStamp.Probe();
            SharedIdleStamp.IdleStampStage = (stage, probe) =>
            {
                if (stage == "capture") CopyFiles(probe, captured);
                else if (stage == "validate") CopyFiles(captured, probe);
            };
            return captured;
        }

        [OneFileTheory]
        [MemberData(nameof(Fields))]
        public void Reuse_refuses_when_one_probed_field_differs(string field)
        {
            var table = SeedAndLinger();
            SharedIdleStamp.IdleStampStage = (stage, probe) => { if (stage == "validate") Alter(probe, field); };
            using (var db = new LiteDatabase(Connection(60000)))
            {
                Engine(db).MappedReaderTable.Should().NotBeSameAs(table);
                Docs(db).Should().Equal("1=saved");
            }
            table.Closed.Should().BeTrue();
            _stages.Should().NotContain("exclusive", "a foreign drain never enters final close");
        }

        [OneFileTheory]
        [MemberData(nameof(Fields))]
        public void Drain_is_foreign_when_one_probed_field_differs(string field)
        {
            SeedAndLinger();
            SharedIdleStamp.IdleStampStage = (stage, probe) => { if (stage == "validate") Alter(probe, field); };
            SharedParticipantRegistry.ReleaseIdle(Filename).Should().BeTrue();
            _stages.Should().NotContain(new[] { "exclusive", "write", "retired" }, "a foreign drain neither opens storage nor retires the authority");
        }

        [OneFileFact]
        public void Reuse_refuses_a_new_file_identity_even_when_the_probe_matches()
        {
            CaptureThenReplay();
            var table = SeedAndLinger();
            var bytes = TempFile.ReadAllBytesShared(Filename);
            File.Delete(Filename);
            File.WriteAllBytes(Filename, bytes);
            // Only the opener's native admission identity differs from the participant's.
            using var db = new LiteDatabase(Connection(60000));
            Engine(db).MappedReaderTable.Should().NotBeSameAs(table, "its admission locks are on the unlinked inode");
            Docs(db).Should().Equal("1=saved");
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async System.Threading.Tasks.Task Content_words_alone_make_a_coordinated_mismatch(bool drain)
        {
            CaptureThenReplay();
            var table = SeedAndLinger();
            // From S3b the ticker drains on moved content words by itself; hold it so that this
            // validation (the drain's, or the reuse's in Attach) is the one that sees the commit.
            using (new SharedLingerTickHold(table))
            {
                // A commit elsewhere moves the committed version; the replayed probe hides its WAL.
                await MvccProcess.Run("one-file-linger-change", Filename, null);
                if (drain) SharedParticipantRegistry.ReleaseIdle(Filename).Should().BeTrue();
                else
                {
                    using var db = new LiteDatabase(Connection(60000));
                    Engine(db).MappedReaderTable.Should().NotBeSameAs(table);
                    Docs(db).Should().Equal("1=changed");
                }
            }
            table.Closed.Should().BeTrue();
            _stages.Should().Contain("write", "a coordinated mismatch drains through the full final close");
            SharedIdleStamp.IdleStampStage = null;
            LiteDatabase.ReleaseAllIdle();
            using var direct = new LiteDatabase(Filename);
            Docs(direct).Should().Equal("1=changed");
        }

        private static string Words(SharedMemoryMap map) => string.Join(",",
            map.Load(SharedMemoryLayout.CommittedVersion), map.Load(SharedMemoryLayout.StructuralEpoch),
            map.Load(SharedMemoryLayout.ReuseEpoch), map.Load(SharedMemoryLayout.ResetEpoch));

        /// <summary>The content words as a process that is not attached reads them from -shm.</summary>
        private string WordsOnDisk()
        {
            var bytes = TempFile.ReadAllBytesShared(SharedMemoryAuthority.PathFor(Filename));
            long At(int offset) => BitConverter.ToInt64(bytes, offset);
            return string.Join(",", At(SharedMemoryLayout.CommittedVersion), At(SharedMemoryLayout.StructuralEpoch),
                At(SharedMemoryLayout.ReuseEpoch), At(SharedMemoryLayout.ResetEpoch));
        }

        [OneFileFact]
        public async System.Threading.Tasks.Task Commit_and_checkpoints_move_a_content_word()
        {
            // Truncation next to attached processes off for this engine: the checkpoint next to the
            // child below then only backfills, which is the case this test is about.
            using var db = new LiteDatabase(new SharedEngine(new LiteDB.Engine.EngineSettings
                { Filename = Filename, SharedOneFile = true, SharedTruncateWithPeers = false }), disposeOnClose: true);
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "saved" });
            var map = Engine(db).MappedReaderTable.Authority.Map;
            var initial = Words(map);
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2, ["value"] = "newer" });
            var committed = Words(map);
            committed.Should().NotBe(initial, "a commit moves the committed version");
            // Another attached process forbids truncation: the checkpoint only backfills.
            using (var child = new MvccProcess("one-file-reader-hold", Filename, null))
            {
                await child.Expect("ready");
                await child.ReadLine(TimeSpan.FromSeconds(20));
                // The child's attach can end our tenure, whose close may already truncate: commit
                // again next to the attached child, so the checkpoint below has WAL content to backfill.
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 3, ["value"] = "next to the child" });
                var attachedCommit = Words(map);
                db.Checkpoint();
                var partial = Words(map);
                var log = new FileInfo(FileHelper.GetLogFile(Filename));
                _output.WriteLine("partial checkpoint words: " + attachedCommit + " -> " + partial + ", log " + (log.Exists ? log.Length : -1));
                // A backfill changes no readable content; the WAL keeps it, which the file probe sees.
                (partial != attachedCommit || (log.Exists && log.Length > 0)).Should().BeTrue();
                child.Send("continue");
                await child.Expect("done");
                await child.Finish();
            }
            var beforeTruncation = Words(map);
            db.Checkpoint();
            var truncated = Words(map);
            _output.WriteLine("truncating checkpoint words: " + beforeTruncation + " -> " + truncated);
            truncated.Should().NotBe(beforeTruncation, "a truncation resets the version and moves the structural and reset epochs");
        }

        [OneFileTheory]
        [InlineData("open-begin")]
        [InlineData("commit-version")]
        public async System.Threading.Tasks.Task Writer_death_and_recovering_open_move_a_content_word_or_change_nothing(string cut)
        {
            using (var seed = new LiteDatabase(Connection(0)))
                seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "saved" });
            string before, dead;
            using (var attached = new LiteDatabase(Connection(0)))
            {
                Docs(attached).Should().Equal("1=saved");
                before = Words(Engine(attached).MappedReaderTable.Authority.Map);
                using (var child = new MvccProcess("one-file-publication-hold", Filename, null, cut))
                {
                    await child.Expect("ready");
                    await child.Kill(sharedFilesRemainOpen: true);
                }
                dead = Words(Engine(attached).MappedReaderTable.Authority.Map);
            }
            using var recovered = new LiteDatabase(Connection(0));
            var value = recovered.GetCollection("docs").FindById(1)["value"];
            var after = Words(Engine(recovered).MappedReaderTable.Authority.Map);
            _output.WriteLine(cut + ": before " + before + " dead " + dead + " recovered " + after + " value " + value.ToString());
            if (value == new BsonValue("saved")) value.Should().Be(new BsonValue("saved"), "nothing to detect: content unchanged");
            else after.Should().NotBe(before, "a changed content moves a word relative to an idle stamp");
        }

        public void Dispose()
        {
            SharedIdleStamp.IdleStampStage = null;
            SharedMemoryFinalClose.FinalCloseStage = null;
            LiteDatabase.ReleaseAllIdle();
            WindowsFileRelease.DeleteDirectory(_directory);
        }
    }
}
#endif
