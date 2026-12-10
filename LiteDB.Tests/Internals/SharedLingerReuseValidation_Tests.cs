#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// Files changed while a one-file Shared participant lingers (design v2 section 4.4).
    /// Every case asserts what the next reader sees and what a cold open of the files finds
    /// after every participant is gone. A refusal by Windows sharing semantics is an
    /// acceptable outcome of the change itself; the test then proves nothing was lost.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerReuseValidation_Tests : IDisposable
    {
        public enum Next { Writable, ReadOnly, Expire }

        private readonly ITestOutputHelper _output;
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-linger-reuse-" + Guid.NewGuid().ToString("N"));
        private readonly string _foreign = Path.Combine(SharedMappedDirectory.Root, "litedb-linger-foreign-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        private string Log => FileHelper.GetLogFile(Filename);
        private string Shm => SharedMemoryAuthority.PathFor(Filename);

        public SharedLingerReuseValidation_Tests(ITestOutputHelper output)
        {
            _output = output;
            Directory.CreateDirectory(_directory);
            Directory.CreateDirectory(_foreign);
        }

        private static SharedEngine Engine(LiteDatabase db) => (SharedEngine)typeof(LiteDatabase)
            .GetField("_engine", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(db);

        private ConnectionString Connection(int linger, bool readOnly = false, string filename = null) => new ConnectionString
        {
            Filename = filename ?? Filename, Connection = ConnectionType.Shared, SharedOneFile = true,
            SharedLinger = linger, ReadOnly = readOnly
        };

        private static int Interval(Next next) => next == Next.Expire ? 300 : 60000;

        private static string[] Docs(LiteDatabase db) => db.GetCollection("docs").FindAll()
            .Select(doc => doc["_id"].AsInt32 + "=" + doc["value"].AsString).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        /// <summary>Row 1 through a synchronous close; returns the complete data file of that state.</summary>
        private byte[] SeedOlderCopy()
        {
            using (var db = new LiteDatabase(Connection(0)))
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "saved" });
            File.Exists(Log).Should().BeFalse("a synchronous last close truncates and removes the WAL");
            return TempFile.ReadAllBytesShared(Filename);
        }

        /// <summary>A different database: row 1 has another value, row 9 exists only there.</summary>
        private byte[] ForeignDatabase()
        {
            var path = Path.Combine(_foreign, "other.db");
            using (var db = new LiteDatabase(path))
            {
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "other" });
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 9, ["value"] = "foreign" });
            }
            return File.ReadAllBytes(path);
        }

        /// <summary>
        /// A write request commits row 2, then a read request on the same kind of connection
        /// the next request uses. The participant is idle afterwards.
        /// </summary>
        private SharedMemoryReaderTable Linger(Next next, Action<LiteDatabase> moreWrites = null)
        {
            using (var writer = new LiteDatabase(Connection(Interval(next))))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2, ["value"] = "newer" });
                moreWrites?.Invoke(writer);
            }
            SharedMemoryReaderTable table;
            using (var reader = new LiteDatabase(Connection(Interval(next), next == Next.ReadOnly)))
            {
                for (var i = 0; i < 3; i++) reader.GetCollection("docs").FindById(2)["value"].AsString.Should().Be("newer");
                table = Engine(reader).MappedReaderTable;
            }
            table.Closed.Should().BeFalse("a read request leaves the participant lingering");
            return table;
        }

        /// <summary>What the next request of this process sees.</summary>
        private string[] Observe(Next next, SharedMemoryReaderTable table)
        {
            if (next == Next.Expire)
            {
                SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
                using var cold = new LiteDatabase(Connection(0));
                return Docs(cold);
            }
            using var db = new LiteDatabase(Connection(Interval(next), next == Next.ReadOnly));
            return Docs(db);
        }

        /// <summary>The files alone, after every participant of this process is gone.</summary>
        private string[] Cold()
        {
            LiteDatabase.ReleaseAllIdle();
            using var db = new LiteDatabase(Filename);
            return Docs(db);
        }

        private bool Change(Action change)
        {
            try
            {
                change();
                return true;
            }
            catch (Exception error) when (WindowsFileRelease.IsWindows && (error is IOException || error is UnauthorizedAccessException))
            {
                _output.WriteLine("Windows refused the change while the participant lingers: " + error.Message);
                return false;
            }
        }

        /// <summary>Truncate and rewrite the same file, restoring its modification time.</summary>
        private static void OverwriteInPlace(string path, byte[] bytes)
        {
            var modified = File.GetLastWriteTimeUtc(path);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.SetLength(0);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            File.SetLastWriteTimeUtc(path, modified);
        }

        private void Refused(Next next, SharedMemoryReaderTable table, params string[] expected)
        {
            Observe(next, table).Should().Equal(expected);
            Cold().Should().Equal(expected);
        }

        [OneFileTheory]
        [InlineData(Next.Writable)]
        [InlineData(Next.ReadOnly)]
        [InlineData(Next.Expire)]
        public void Older_copy_written_in_place_is_seen_and_nothing_is_replayed_over_it(Next next)
        {
            var older = SeedOlderCopy();
            var table = Linger(next);
            if (!Change(() => OverwriteInPlace(Filename, older))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Observe(next, table).Should().Equal(new[] { "1=saved" }, "the restored copy has no row 2");
            Cold().Should().Equal(new[] { "1=saved" }, "no retained WAL or cache may be written over the restored copy");
        }

        [OneFileTheory]
        [InlineData(Next.Writable)]
        [InlineData(Next.ReadOnly)]
        [InlineData(Next.Expire)]
        public void Different_database_written_in_place_is_seen(Next next)
        {
            SeedOlderCopy();
            var other = ForeignDatabase();
            var table = Linger(next);
            if (!Change(() => OverwriteInPlace(Filename, other))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Observe(next, table).Should().Equal("1=other", "9=foreign");
            Cold().Should().Equal("1=other", "9=foreign");
        }

        [OneFileTheory]
        [InlineData(Next.Writable)]
        [InlineData(Next.ReadOnly)]
        [InlineData(Next.Expire)]
        public void Zero_length_overwrite_behaves_as_a_cold_open_of_an_empty_file(Next next)
        {
            SeedOlderCopy();
            // Reference: the same kind of open, cold, on another empty file.
            var empty = Path.Combine(_foreign, "empty.db");
            File.WriteAllBytes(empty, Array.Empty<byte>());
            var expected = Outcome(() =>
            {
                using var db = new LiteDatabase(Connection(0, next == Next.ReadOnly, empty));
                return Docs(db);
            });
            LiteDatabase.ReleaseAllIdle();
            var table = Linger(next);
            if (!Change(() => OverwriteInPlace(Filename, Array.Empty<byte>()))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Outcome(() => Observe(next, table)).Should().Be(expected);
            Cold().Should().BeEmpty("the empty file holds no rows of the earlier database");
        }

        private static string Outcome(Func<string[]> read)
        {
            try { return "rows:" + string.Join(",", read()); }
            catch (Exception error) { return "error:" + error.GetType().Name; }
        }

        [OneFileTheory]
        [InlineData(Next.Writable)]
        [InlineData(Next.ReadOnly)]
        [InlineData(Next.Expire)]
        public void Delete_and_recreate_is_seen(Next next)
        {
            SeedOlderCopy();
            var other = ForeignDatabase();
            var table = Linger(next);
            if (!Change(() => File.Delete(Filename))) { Refused(next, table, "1=saved", "2=newer"); return; }
            File.WriteAllBytes(Filename, other);
            Observe(next, table).Should().Equal("1=other", "9=foreign");
            Cold().Should().Equal("1=other", "9=foreign");
        }

        [OneFileTheory]
        [InlineData(Next.Writable)]
        [InlineData(Next.ReadOnly)]
        [InlineData(Next.Expire)]
        public void Rename_over_the_path_is_seen(Next next)
        {
            SeedOlderCopy();
            var incoming = Path.Combine(_directory, "incoming.bin");
            File.WriteAllBytes(incoming, ForeignDatabase());
            var table = Linger(next);
            if (!Change(() => File.Move(incoming, Filename, overwrite: true))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Observe(next, table).Should().Equal("1=other", "9=foreign");
            Cold().Should().Equal("1=other", "9=foreign");
        }

        [OneFileTheory]
        [InlineData(Next.Writable)]
        [InlineData(Next.ReadOnly)]
        [InlineData(Next.Expire)]
        public async Task Directory_recreated_and_bootstrapped_by_another_process_is_seen(Next next)
        {
            SeedOlderCopy();
            var other = ForeignDatabase();
            var table = Linger(next);
            if (!Change(() => Directory.Delete(_directory, recursive: true))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Directory.CreateDirectory(_directory);
            File.WriteAllBytes(Filename, other);
            // The child bootstraps a new -shm next to the new file and changes row 1.
            await MvccProcess.Run("one-file-linger-change", Filename, null);
            Observe(next, table).Should().Equal("1=changed", "9=foreign");
            Cold().Should().Equal("1=changed", "9=foreign");
        }

        [OneFileTheory]
        [InlineData(Next.Writable)]
        [InlineData(Next.ReadOnly)]
        [InlineData(Next.Expire)]
        public void Log_deleted_while_idle_loses_no_acknowledged_commit(Next next)
        {
            SeedOlderCopy();
            var table = Linger(next);
            if (!Change(() => File.Delete(Log))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Observe(next, table).Should().Equal("1=saved", "2=newer");
            Cold().Should().Equal("1=saved", "2=newer");
        }

        [OneFileTheory]
        [InlineData(Next.Writable)]
        [InlineData(Next.ReadOnly)]
        [InlineData(Next.Expire)]
        public void Log_replaced_by_an_older_log_of_the_same_database_changes_nothing(Next next)
        {
            SeedOlderCopy();
            byte[] stale = null;
            var table = Linger(next, writer =>
            {
                // The WAL now holds row 2 only; row 3 commits after this copy.
                stale = TempFile.ReadAllBytesShared(Log);
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 3, ["value"] = "latest" });
            });
            stale.Length.Should().BeGreaterThan(0);
            if (!Change(() => File.WriteAllBytes(Log, stale))) { Refused(next, table, "1=saved", "2=newer", "3=latest"); return; }
            Observe(next, table).Should().Equal("1=saved", "2=newer", "3=latest");
            Cold().Should().Equal("1=saved", "2=newer", "3=latest");
        }

        [OneFileTheory]
        [InlineData(Next.Writable, false)]
        [InlineData(Next.ReadOnly, false)]
        [InlineData(Next.Expire, false)]
        [InlineData(Next.Writable, true)]
        [InlineData(Next.ReadOnly, true)]
        [InlineData(Next.Expire, true)]
        public async Task Shm_deleted_or_replaced_while_idle_is_not_reused(Next next, bool replace)
        {
            SeedOlderCopy();
            var table = Linger(next);
            var copy = Path.Combine(_directory, "copy.bin");
            if (replace) File.WriteAllBytes(copy, TempFile.ReadAllBytesShared(Shm));
            if (!Change(() =>
            {
                File.Delete(Shm);
                if (replace) File.Move(copy, Shm);
            })) { Refused(next, table, "1=saved", "2=newer"); return; }
            // Another process coordinates through the new -shm and changes row 1.
            await MvccProcess.Run("one-file-linger-change", Filename, null);
            Observe(next, table).Should().Equal("1=changed", "2=newer");
            Cold().Should().Equal("1=changed", "2=newer");
        }

        [OneFileFact]
        public async Task Direct_open_waits_for_an_idle_close_already_in_progress()
        {
            SeedOlderCopy();
            SharedMemoryReaderTable table;
            using (var reader = new LiteDatabase(Connection(100)))
            {
                Docs(reader).Should().Equal("1=saved");
                table = Engine(reader).MappedReaderTable;
            }
            table.Closed.Should().BeFalse();
            using var reached = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage != "exclusive" || reached.IsSet) return;
                reached.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Idle close was not resumed.");
            };
            Task<string[]> direct = null;
            try
            {
                reached.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the interval expires and its close starts");
                direct = Task.Run(() =>
                {
                    using var db = new LiteDatabase(Filename);
                    return Docs(db);
                });
                await Task.Delay(100);
                direct.IsCompleted.Should().BeFalse("the Direct open waits for the close that started from idle");
            }
            finally
            {
                resume.Set();
                try { if (direct != null) (await direct).Should().Equal("1=saved"); }
                finally { SharedMemoryFinalClose.FinalCloseStage = null; }
            }
            table.Closed.Should().BeTrue();
        }

        public void Dispose()
        {
            SharedMemoryFinalClose.FinalCloseStage = null;
            LiteDatabase.ReleaseAllIdle();
            WindowsFileRelease.DeleteDirectory(_directory);
            WindowsFileRelease.DeleteDirectory(_foreign);
        }
    }
}
#endif
