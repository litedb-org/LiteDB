#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>Clean-idle entry, stamp failures and same-process exclusive opens (linger slice S1).</summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerContainment_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-linger-s1-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        public SharedLingerContainment_Tests() => Directory.CreateDirectory(_directory);

        private static SharedEngine Engine(LiteDatabase db) => (SharedEngine)typeof(LiteDatabase)
            .GetField("_engine", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(db);

        private ConnectionString Connection(int linger) => new ConnectionString
        { Filename = Filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = linger };

        private static string[] Docs(LiteDatabase db) => db.GetCollection("docs").FindAll()
            .Select(doc => doc["_id"].AsInt32 + "=" + doc["value"].AsString).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        private void Seed()
        {
            using var db = new LiteDatabase(Connection(0));
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "saved" });
        }

        private SharedMemoryReaderTable ReadAndLinger(int linger)
        {
            using var db = new LiteDatabase(Connection(linger));
            Docs(db).Should().Equal("1=saved");
            return Engine(db).MappedReaderTable;
        }

        [OneFileFact]
        public void Failed_probe_at_idle_entry_closes_synchronously()
        {
            Seed();
            SharedIdleStamp.IdleStampStage = (stage, _) => { if (stage == "capture") throw new IOException("injected header read failure"); };
            SharedMemoryReaderTable table;
            try { table = ReadAndLinger(60000); }
            finally { SharedIdleStamp.IdleStampStage = null; }
            table.Closed.Should().BeTrue("a stamp that cannot be read never lets the participant linger");
            using var direct = new LiteDatabase(Filename);
            Docs(direct).Should().Equal("1=saved");
        }

        [OneFileFact]
        public void Failed_probe_at_reuse_is_a_mismatch_and_its_drain_opens_no_storage()
        {
            Seed();
            var table = ReadAndLinger(60000);
            table.Closed.Should().BeFalse();
            var storage = 0;
            SharedMemoryFinalClose.FinalCloseStage = stage => { if (stage == "exclusive") Interlocked.Increment(ref storage); };
            SharedIdleStamp.IdleStampStage = (stage, _) => { if (stage == "validate") throw new IOException("injected header read failure"); };
            try
            {
                using var db = new LiteDatabase(Connection(60000));
                Engine(db).MappedReaderTable.Should().NotBeSameAs(table, "an unreadable stamp is never reused");
                table.Closed.Should().BeTrue();
                storage.Should().Be(0, "a foreign drain does not reach the final close");
                Docs(db).Should().Equal("1=saved");
            }
            finally
            {
                SharedIdleStamp.IdleStampStage = null;
                SharedMemoryFinalClose.FinalCloseStage = null;
            }
        }

        [OneFileTheory]
        [InlineData("capture")]
        [InlineData("validate")]
        public async Task Unexpected_probe_failure_never_leaves_the_participant_closing(string stage)
        {
            Seed();
            SharedMemoryReaderTable table = null;
            SharedIdleStamp.IdleStampStage = (current, _) => { if (current == stage) throw new InvalidOperationException("injected unexpected failure"); };
            try
            {
                // Bounded: a participant left closing would make the next open wait forever.
                var run = Task.Run(() =>
                {
                    table = ReadAndLinger(60000);
                    if (stage == "validate") LiteDatabase.ReleaseIdle(Filename);
                    using var db = new LiteDatabase(Connection(60000));
                    return Docs(db);
                });
                (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(run, "the participant must not stay closing");
                (await run).Should().Equal("1=saved");
            }
            finally { SharedIdleStamp.IdleStampStage = null; }
            table.Closed.Should().BeTrue("a failed capture never lingers; a failed validation is a foreign drain");
        }

        [OneFileFact]
        public async Task Remote_writer_while_idle_retires_the_participant_and_its_change_is_seen()
        {
            Seed();
            var table = ReadAndLinger(60000);
            await MvccProcess.Run("one-file-linger-change", Filename, null);
            using var db = new LiteDatabase(Connection(60000));
            Engine(db).MappedReaderTable.Should().NotBeSameAs(table, "a coordinated writer moved the tenure epoch");
            table.Closed.Should().BeTrue();
            Docs(db).Should().Equal("1=changed");
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Absent_or_empty_log_counts_as_clean(bool emptyLog)
        {
            Seed();
            File.Exists(FileHelper.GetLogFile(Filename)).Should().BeFalse();
            SharedMemoryReaderTable table;
            using (var reader = new LiteDatabase(Connection(60000)))
            {
                Docs(reader).Should().Equal("1=saved");
                table = Engine(reader).MappedReaderTable;
                // Created after the bootstrap core closed (which deletes an empty WAL), so it
                // is present when the participant goes idle.
                if (emptyLog) File.WriteAllBytes(FileHelper.GetLogFile(Filename), Array.Empty<byte>());
            }
            table.Closed.Should().BeFalse();
            File.Exists(FileHelper.GetLogFile(Filename)).Should().Be(emptyLog);
            using (var db = new LiteDatabase(Connection(60000)))
            {
                Engine(db).MappedReaderTable.Should().BeSameAs(table);
                Docs(db).Should().Equal("1=saved");
            }
            SharedParticipantRegistry.ReleaseIdle(Filename).Should().BeTrue();
            // The clean drain opens no storage, so an empty -log is left as found (as a
            // read-only participant's final close leaves it); the next writable close removes it.
            File.Exists(FileHelper.GetLogFile(Filename)).Should().Be(emptyLog);
            using (var db = new LiteDatabase(Connection(0)))
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2, ["value"] = "newer" });
            File.Exists(FileHelper.GetLogFile(Filename)).Should().BeFalse();
        }

        [OneFileFact]
        public async Task Cold_writable_attach_elsewhere_that_only_reads_does_not_retire_the_idle_participant()
        {
            Seed();
            var table = ReadAndLinger(60000);
            // Its writable attach moves the writer-tenure epoch and fence, not the content words.
            using (var child = new MvccProcess("one-file-linger-read", Filename, null))
            {
                (await child.ReadLine(TimeSpan.FromSeconds(20))).Should().Be("saved");
                await child.Expect("done");
                await child.Finish();
            }
            using var db = new LiteDatabase(Connection(60000));
            Engine(db).MappedReaderTable.Should().BeSameAs(table);
            Docs(db).Should().Equal("1=saved");
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Clean_idle_close_opens_no_storage_and_retires_the_authority(bool expire)
        {
            Seed();
            var before = TempFile.ReadAllBytesShared(Filename);
            var stages = new System.Collections.Concurrent.ConcurrentQueue<string>();
            SharedMemoryFinalClose.FinalCloseStage = stages.Enqueue;
            try
            {
                var table = ReadAndLinger(expire ? 50 : 60000);
                if (!expire) SharedParticipantRegistry.ReleaseIdle(Filename).Should().BeTrue();
                SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            }
            finally { SharedMemoryFinalClose.FinalCloseStage = null; }
            stages.Should().Contain("retired").And.NotContain("write", "nothing was written since the stamp (design 4.3, I5)");
            TempFile.ReadAllBytesShared(Filename).Should().Equal(before);
            File.Exists(FileHelper.GetLogFile(Filename)).Should().BeFalse();
            using var direct = new LiteDatabase(Filename);
            Docs(direct).Should().Equal("1=saved");
        }

        [OneFileFact]
        public void Unchanged_files_reuse_the_idle_participant()
        {
            Seed();
            var table = ReadAndLinger(60000);
            using (var db = new LiteDatabase(Connection(60000)))
            {
                Engine(db).MappedReaderTable.Should().BeSameAs(table);
                Docs(db).Should().Equal("1=saved");
            }
            table.Closed.Should().BeFalse();
            LiteDatabase.ReleaseIdle(Filename);
            table.Closed.Should().BeTrue();
        }

        [OneFileFact]
        public async Task Direct_open_waits_for_an_idle_close_already_in_progress()
        {
            Seed();
            var table = ReadAndLinger(100);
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

        [OneFileFact]
        public async Task Waiting_for_an_idle_close_holds_no_process_wide_lock()
        {
            Seed();
            var other = Path.Combine(_directory, "other.db");
            using (var seed = new LiteDatabase(other)) seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 5, ["value"] = "other" });
            var table = ReadAndLinger(100);
            using var reached = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage != "exclusive" || reached.IsSet) return;
                reached.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Idle close was not resumed.");
            };
            Task<string[]> waiting = null;
            try
            {
                reached.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                waiting = Task.Run(() =>
                {
                    using var db = new LiteDatabase(Filename);
                    return Docs(db);
                });
                await Task.Delay(100);
                waiting.IsCompleted.Should().BeFalse("this Direct open waits for the idle close of its database");
                // A Direct open of another database must not queue behind that wait.
                var unrelated = Task.Run(() =>
                {
                    using var db = new LiteDatabase(other);
                    return Docs(db);
                });
                (await Task.WhenAny(unrelated, Task.Delay(TimeSpan.FromSeconds(2)))).Should().BeSameAs(unrelated,
                    "no process-wide lock is held while waiting for an idle close");
                (await unrelated).Should().Equal("5=other");
            }
            finally
            {
                resume.Set();
                try { if (waiting != null) (await waiting).Should().Equal("1=saved"); }
                finally { SharedMemoryFinalClose.FinalCloseStage = null; }
            }
            table.Closed.Should().BeTrue();
        }

        [OneFileFact]
        public async Task Wait_for_an_idle_close_is_bounded()
        {
            Seed();
            var table = ReadAndLinger(50);
            using var reached = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage != "exclusive" || reached.IsSet) return;
                reached.Set();
                resume.Wait(TimeSpan.FromSeconds(20));
            };
            var bound = SharedMemoryReaderTable.IdleCloseWait;
            SharedMemoryReaderTable.IdleCloseWait = TimeSpan.FromMilliseconds(300);
            try
            {
                reached.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var direct = Task.Run(() => new LiteDatabase(Filename).Dispose());
                (await Task.WhenAny(direct, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(direct, "the wait is bounded");
                watch.Stop();
                Func<Task> refused = () => direct;
                await refused.Should().ThrowAsync<IOException>("an idle close that outlives the bound leaves the opener refused");
                watch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
            }
            finally
            {
                SharedMemoryReaderTable.IdleCloseWait = bound;
                resume.Set();
                SharedMemoryFinalClose.FinalCloseStage = null;
            }
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            using var reopened = new LiteDatabase(Filename);
            Docs(reopened).Should().Equal("1=saved");
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Final_close_never_touches_a_deleted_or_replaced_file(bool replace)
        {
            // shared linger=0: the ordinary final close, with WAL content, after the path changed.
            Seed();
            // A byte copy of the same database carries the same WAL salt: without the identity
            // guard the retained WAL would replay into it.
            var replacement = TempFile.ReadAllBytesShared(Filename);
            var db = new LiteDatabase(Connection(0));
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2, ["value"] = "newer" });
            File.Exists(FileHelper.GetLogFile(Filename)).Should().BeTrue();
            try { File.Delete(Filename); }
            catch (IOException) when (WindowsFileRelease.IsWindows)
            {
                // Windows refuses while the connection is open; nothing to prove there.
                db.Dispose();
                return;
            }
            if (replace) File.WriteAllBytes(Filename, replacement);
            db.Dispose();
            if (replace) TempFile.ReadAllBytesShared(Filename).Should().Equal(replacement, "the old WAL is never checkpointed into another file");
            else File.Exists(Filename).Should().BeFalse("final close never recreates a deleted file");
        }

        [OneFileFact]
        public void Direct_open_is_still_refused_during_an_ordinary_close()
        {
            Seed();
            using var reached = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var db = new LiteDatabase(Connection(60000));
            // The last connection never held the writer tenure and its one reacquisition is refused (main
            // is held until it times out), so no idle checkpoint runs in it: the WAL content its sibling
            // left makes this an ordinary close, not one from idle.
            using (var writer = new LiteDatabase(Connection(60000)))
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2, ["value"] = "newer" });
            File.Exists(FileHelper.GetLogFile(Filename)).Should().BeTrue();
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage != "exclusive" || reached.IsSet) return;
                reached.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Close was not resumed.");
            };
            var closer = new Thread(() =>
            {
                using var hold = new SharedLingerMainHold(Filename);
                SharedEngine.IdleCheckpointStage = stage => { if (stage == "reacquire-timeout") hold.Release(); };
                try { db.Dispose(); }
                finally { SharedEngine.IdleCheckpointStage = null; }
            }) { IsBackground = true };
            try
            {
                closer.Start();
                reached.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                Action direct = () => new LiteDatabase(Filename).Dispose();
                direct.Should().Throw<IOException>("only a close that began from idle is waited for");
            }
            finally
            {
                resume.Set();
                closer.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
                SharedMemoryFinalClose.FinalCloseStage = null;
            }
            using var reopened = new LiteDatabase(Filename);
            Docs(reopened).Should().Equal("1=saved", "2=newer");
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
