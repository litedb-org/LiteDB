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
    /// <summary>In-place, replacement, WAL and -shm changes while idle (design v2.1 4.4).</summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerReuseValidation_Tests : SharedLingerReuseFixture
    {
        public SharedLingerReuseValidation_Tests(ITestOutputHelper output) : base(output) { }

        [OneFileTheory]
        [InlineData(LingerNext.Writable, false)]
        [InlineData(LingerNext.ReadOnly, false)]
        [InlineData(LingerNext.Expire, false)]
        [InlineData(LingerNext.Writable, true)]
        [InlineData(LingerNext.ReadOnly, true)]
        [InlineData(LingerNext.Expire, true)]
        public void Older_copy_written_in_place_is_seen_and_nothing_is_replayed_over_it(LingerNext next, bool encrypted)
        {
            if (encrypted) _password = "linger-secret";
            var older = SeedOlderCopy();
            var table = Linger(next);
            // Only the content can differ: same size, modification time restored.
            new FileInfo(Filename).Length.Should().Be(older.Length);
            if (!Change(() => OverwriteInPlace(Filename, older))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Observe(next, table).Should().Equal(new[] { "1=saved" }, "the restored copy has no row 2");
            Cold().Should().Equal(new[] { "1=saved" }, "no retained WAL or cache may be written over the restored copy");
        }

        [OneFileTheory]
        [InlineData(LingerNext.Writable, false)]
        [InlineData(LingerNext.ReadOnly, false)]
        [InlineData(LingerNext.Expire, false)]
        [InlineData(LingerNext.Writable, true)]
        [InlineData(LingerNext.ReadOnly, true)]
        [InlineData(LingerNext.Expire, true)]
        public void Different_database_written_in_place_is_seen(LingerNext next, bool encrypted)
        {
            if (encrypted) _password = "linger-secret";
            SeedOlderCopy();
            var other = ForeignDatabase();
            var table = Linger(next);
            if (!Change(() => OverwriteInPlace(Filename, other))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Observe(next, table).Should().Equal("1=other", "9=foreign");
            Cold().Should().Equal("1=other", "9=foreign");
        }

        [OneFileTheory]
        [InlineData(LingerNext.Writable)]
        [InlineData(LingerNext.ReadOnly)]
        [InlineData(LingerNext.Expire)]
        public void Zero_length_overwrite_behaves_as_a_cold_open_of_an_empty_file(LingerNext next)
        {
            SeedOlderCopy();
            // Reference: the same kind of open, cold, on another empty file.
            var empty = Path.Combine(_foreign, "empty.db");
            File.WriteAllBytes(empty, Array.Empty<byte>());
            var expected = Outcome(() =>
            {
                using var db = new LiteDatabase(Connection(0, next == LingerNext.ReadOnly, empty));
                return Docs(db);
            });
            LiteDatabase.ReleaseAllIdle();
            var table = Linger(next);
            if (!Change(() => OverwriteInPlace(Filename, Array.Empty<byte>()))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Outcome(() => Observe(next, table)).Should().Be(expected);
            Cold().Should().BeEmpty("the empty file holds no rows of the earlier database");
        }

        [OneFileTheory]
        [InlineData(LingerNext.Writable)]
        [InlineData(LingerNext.ReadOnly)]
        [InlineData(LingerNext.Expire)]
        public void Delete_and_recreate_is_seen(LingerNext next)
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
        [InlineData(LingerNext.Writable)]
        [InlineData(LingerNext.ReadOnly)]
        [InlineData(LingerNext.Expire)]
        public void Rename_over_the_path_is_seen(LingerNext next)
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
        [InlineData(LingerNext.Writable)]
        [InlineData(LingerNext.ReadOnly)]
        [InlineData(LingerNext.Expire)]
        public async Task Directory_recreated_and_bootstrapped_by_another_process_is_seen(LingerNext next)
        {
            SeedOlderCopy();
            var other = ForeignDatabase();
            var table = Linger(next);
            // The mapped -shm goes first: where Windows refuses it, nothing else was removed.
            if (!Change(() =>
            {
                File.Delete(Shm);
                Directory.Delete(_directory, recursive: true);
            })) { Refused(next, table, "1=saved", "2=newer"); return; }
            Directory.CreateDirectory(_directory);
            File.WriteAllBytes(Filename, other);
            // The child bootstraps a new -shm next to the new file and changes row 1.
            await MvccProcess.Run("one-file-linger-change", Filename, null);
            Observe(next, table).Should().Equal("1=changed", "9=foreign");
            Cold().Should().Equal("1=changed", "9=foreign");
        }

        [OneFileTheory]
        [InlineData(LingerNext.Writable)]
        [InlineData(LingerNext.ReadOnly)]
        [InlineData(LingerNext.Expire)]
        public void Log_deleted_while_idle_loses_no_acknowledged_commit(LingerNext next)
        {
            SeedOlderCopy();
            // Only a clean participant lingers, so the -log that exists at idle is empty.
            var table = Linger(next, whileReading: () => File.WriteAllBytes(Log, Array.Empty<byte>()));
            File.Exists(Log).Should().BeTrue("an empty -log is present at idle");
            if (!Change(() => File.Delete(Log))) { Refused(next, table, "1=saved", "2=newer"); return; }
            Observe(next, table).Should().Equal("1=saved", "2=newer");
            Cold().Should().Equal("1=saved", "2=newer");
        }

        [OneFileTheory]
        [InlineData(LingerNext.Writable, false)]
        [InlineData(LingerNext.ReadOnly, false)]
        [InlineData(LingerNext.Expire, false)]
        [InlineData(LingerNext.Writable, true)]
        [InlineData(LingerNext.ReadOnly, true)]
        [InlineData(LingerNext.Expire, true)]
        public void Log_replaced_by_an_older_log_of_the_same_database_is_refused_and_changes_nothing(LingerNext next, bool encrypted)
        {
            if (encrypted) _password = "linger-secret";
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
            // Nothing tells this log from one with commits that the data file never had: it is kept (D-44).
            var data = TempFile.ReadAllBytesShared(Filename);
            FluentActions.Invoking(() => Observe(next, table)).Should().Throw<LiteException>()
                .Which.Should().Match<LiteException>(x => x.ErrorCode == LiteException.INVALID_DATABASE && x.Message.StartsWith("Cannot open this database"));
            TempFile.ReadAllBytesShared(Log).Should().Equal(stale);
            TempFile.ReadAllBytesShared(Filename).Should().Equal(data);
            File.Delete(Log);
            Observe(next, table).Should().Equal("1=saved", "2=newer", "3=latest");
            Cold().Should().Equal("1=saved", "2=newer", "3=latest");
        }

        [OneFileTheory]
        [InlineData(LingerNext.Writable, false)]
        [InlineData(LingerNext.ReadOnly, false)]
        [InlineData(LingerNext.Expire, false)]
        [InlineData(LingerNext.Writable, true)]
        [InlineData(LingerNext.ReadOnly, true)]
        [InlineData(LingerNext.Expire, true)]
        public async Task Shm_deleted_or_replaced_while_idle_is_not_reused(LingerNext next, bool replace)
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

    }
}
#endif
