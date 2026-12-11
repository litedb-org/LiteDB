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

        public SharedLingerStampComponents_Tests()
        {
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
            // A commit elsewhere moves the committed version; the replayed probe hides its WAL.
            await MvccProcess.Run("one-file-linger-change", Filename, null);
            if (drain) SharedParticipantRegistry.ReleaseIdle(Filename).Should().BeTrue();
            else
            {
                using var db = new LiteDatabase(Connection(60000));
                Engine(db).MappedReaderTable.Should().NotBeSameAs(table);
                Docs(db).Should().Equal("1=changed");
            }
            table.Closed.Should().BeTrue();
            _stages.Should().Contain("write", "a coordinated mismatch drains through the full final close");
            SharedIdleStamp.IdleStampStage = null;
            LiteDatabase.ReleaseAllIdle();
            using var direct = new LiteDatabase(Filename);
            Docs(direct).Should().Equal("1=changed");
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
