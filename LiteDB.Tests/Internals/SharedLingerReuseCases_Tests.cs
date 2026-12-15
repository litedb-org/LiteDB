#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>Design v2.1 4.4 rows 4b, 7, 7b (current salt), identity-only 4 and 5, 8 (-shm alone), and the coordinated drain.</summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerReuseCases_Tests : SharedLingerReuseFixture
    {
        public SharedLingerReuseCases_Tests(ITestOutputHelper output) : base(output) { }

        /// <summary>The next request; for a reopen also whether the idle participant was reused.</summary>
        private string[] Next(LingerNext next, SharedMemoryReaderTable table, out bool reused)
        {
            reused = false;
            if (next == LingerNext.Expire) return Observe(next, table);
            using var db = new LiteDatabase(Connection(Interval(next), next == LingerNext.ReadOnly));
            reused = ReferenceEquals(Engine(db).MappedReaderTable, table);
            return Docs(db);
        }

        [OneFileTheory]
        [InlineData(LingerNext.Writable)]
        [InlineData(LingerNext.ReadOnly)]
        [InlineData(LingerNext.Expire)]
        public void Delete_only_behaves_as_a_cold_open_of_a_missing_file(LingerNext next)
        {
            SeedOlderCopy();
            var missing = Path.Combine(_foreign, "missing.db");
            var expected = Outcome(() =>
            {
                using var db = new LiteDatabase(Connection(0, next == LingerNext.ReadOnly, missing));
                return Docs(db);
            });
            LiteDatabase.ReleaseAllIdle();
            var table = Linger(next);
            if (!Change(() => File.Delete(Filename))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Outcome(() => Next(next, table, out _)).Should().Be(expected);
            LiteDatabase.ReleaseAllIdle();
            if (next == LingerNext.ReadOnly) File.Exists(Filename).Should().BeFalse("a read-only open never creates the file");
            else Cold().Should().BeEmpty("the new file holds no rows of the deleted database");
        }

        [OneFileTheory]
        [InlineData(LingerNext.Writable)]
        [InlineData(LingerNext.ReadOnly)]
        [InlineData(LingerNext.Expire)]
        public void Empty_log_appearing_while_idle_changes_nothing(LingerNext next)
        {
            SeedOlderCopy();
            var table = Linger(next);
            File.Exists(Log).Should().BeFalse();
            if (!Change(() => File.WriteAllBytes(Log, Array.Empty<byte>()))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Next(next, table, out var reused).Should().Equal("1=saved", "2=newer");
            if (next != LingerNext.Expire) reused.Should().BeTrue("an empty WAL is clean");
            Cold().Should().Equal("1=saved", "2=newer");
        }

        [OneFileTheory]
        [InlineData(LingerNext.Writable)]
        [InlineData(LingerNext.ReadOnly)]
        [InlineData(LingerNext.Expire)]
        public void Log_with_the_current_salt_restored_while_idle_is_replayed_and_seen(LingerNext next)
        {
            SeedOlderCopy();
            var table = Linger(next);
            // A WAL written against a byte copy of the current file carries the current salt:
            // the restored pair is a valid database with row 7.
            var copy = Path.Combine(_foreign, "copy.db");
            File.WriteAllBytes(copy, TempFile.ReadAllBytesShared(Filename));
            byte[] log;
            using (var db = new LiteDatabase(Connection(0, filename: copy)))
            {
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 7, ["value"] = "restored" });
                log = TempFile.ReadAllBytesShared(FileHelper.GetLogFile(copy));
            }
            log.Length.Should().BeGreaterThan(0);
            if (!Change(() => File.WriteAllBytes(Log, log))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Next(next, table, out var reused).Should().Equal("1=saved", "2=newer", "7=restored");
            reused.Should().BeFalse();
            Cold().Should().Equal("1=saved", "2=newer", "7=restored");
        }

        [OneFileTheory]
        [InlineData(LingerNext.Writable, false)]
        [InlineData(LingerNext.ReadOnly, false)]
        [InlineData(LingerNext.Expire, false)]
        [InlineData(LingerNext.Writable, true)]
        [InlineData(LingerNext.ReadOnly, true)]
        [InlineData(LingerNext.Expire, true)]
        public void Identity_only_replacement_is_not_reused(LingerNext next, bool rename)
        {
            SeedOlderCopy();
            var table = Linger(next);
            var bytes = TempFile.ReadAllBytesShared(Filename);
            var modified = File.GetLastWriteTimeUtc(Filename);
            var incoming = Path.Combine(_directory, "incoming.bin");
            if (rename)
            {
                File.WriteAllBytes(incoming, bytes);
                File.SetLastWriteTimeUtc(incoming, modified);
            }
            // Same bytes, same modification time, another file.
            if (!Change(() =>
            {
                if (rename) File.Move(incoming, Filename, overwrite: true);
                else
                {
                    File.Delete(Filename);
                    File.WriteAllBytes(Filename, bytes);
                    File.SetLastWriteTimeUtc(Filename, modified);
                }
            })) { Refused(next, table, "1=saved", "2=newer"); return; }
            Next(next, table, out var reused).Should().Equal("1=saved", "2=newer");
            reused.Should().BeFalse("the participant's admission and storage are on the old file");
            Cold().Should().Equal("1=saved", "2=newer");
        }

        [OneFileTheory]
        [InlineData(LingerNext.Writable)]
        [InlineData(LingerNext.ReadOnly)]
        [InlineData(LingerNext.Expire)]
        public void Shm_replaced_alone_is_not_reused(LingerNext next)
        {
            SeedOlderCopy();
            var table = Linger(next);
            var copy = Path.Combine(_directory, "copy.bin");
            File.WriteAllBytes(copy, TempFile.ReadAllBytesShared(Shm));
            if (!Change(() =>
            {
                File.Delete(Shm);
                File.Move(copy, Shm);
            })) { Refused(next, table, "1=saved", "2=newer"); return; }
            Next(next, table, out var reused).Should().Equal("1=saved", "2=newer");
            reused.Should().BeFalse("other processes coordinate through the new -shm");
            Cold().Should().Equal("1=saved", "2=newer");
        }

        [OneFileFact]
        public async Task Expiry_after_a_commit_elsewhere_checkpoints_it_into_the_data_file()
        {
            SeedOlderCopy();
            var stages = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var table = Linger(LingerNext.Expire);
            await MvccProcess.Run("one-file-linger-change", Filename, null);
            SharedMemoryFinalClose.FinalCloseStage = stages.Enqueue;
            File.Exists(Log).Should().BeTrue("the child's WAL stays while this process is attached");
            try
            {
                // The coordinated drain runs the full final close: checkpoint and truncate.
                Observe(LingerNext.Expire, table, coordinated: true).Should().Equal("1=changed", "2=newer");
            }
            finally { SharedMemoryFinalClose.FinalCloseStage = null; }
            stages.Should().Contain("checkpointed");
            // The data file alone holds the commit made elsewhere.
            var alone = Path.Combine(_foreign, "alone.db");
            File.Copy(Filename, alone);
            using var db = new LiteDatabase(alone);
            Docs(db).Should().Equal("1=changed", "2=newer");
        }
    }
}
#endif
