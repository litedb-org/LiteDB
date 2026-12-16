#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Internals
{
    /// <summary>
    /// The early WAL flush is a hint: a failure must reach the next WAL barrier (it may have consumed
    /// the error that barrier needs), a barrier never runs while it is in flight, and nothing outlives
    /// close. Production runs it only on Windows overlapped handles; these tests force it on every OS.
    /// </summary>
    public class WalEarlyFlush_Tests
    {
        private const int Documents = 700; // ~1 page each: more than WalEarlyFlush.Interval in one commit.

        [Fact]
        public void A_failed_early_flush_stops_the_checkpoint_before_any_data_write_and_recovery_keeps_every_commit()
        {
            using var file = new TempFile();
            using var ran = new ManualResetEventSlim();
            var calls = 0;
            var settings = Settings(file, () =>
            {
                Interlocked.Increment(ref calls);
                ran.Set();
                return new IOException("injected early flush failure");
            });
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                Insert(db, 0, Documents);
                var early = EarlyFlush(engine);
                early.Should().NotBeNull();
                early.Started.Should().BeGreaterThan(0);
                // Close would withdraw a flush still queued on a busy pool; let it run first.
                ran.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                early.Close();
                Volatile.Read(ref calls).Should().BeGreaterThan(0);
                var data = TempFile.ReadAllBytesShared(file.Filename);
                Action checkpoint = () => db.Checkpoint();
                checkpoint.Should().Throw<IOException>().Where(error => Describes(error, "injected early flush failure"));
                TempFile.ReadAllBytesShared(file.Filename).Should().Equal(data, "no data page may be written after a failed WAL flush");
                Action write = () => Insert(db, Documents, 1);
                write.Should().Throw<Exception>("the engine stops after the failed barrier");
            }
            for (var open = 0; open < 2; open++)
            {
                using var db = new LiteDatabase(file.Filename);
                Verify(db, Documents);
            }
        }

        [Fact]
        public void A_sync_the_storage_cannot_do_only_turns_the_hint_off()
        {
            using var file = new TempFile();
            using var ran = new ManualResetEventSlim();
            var settings = Settings(file, () =>
            {
                ran.Set();
                return new UnauthorizedAccessException("cannot sync");
            });
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                Insert(db, 0, Documents);
                var early = EarlyFlush(engine);
                ran.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                early.Close();
                early.Disabled.Should().BeTrue();
                db.Checkpoint();
                Insert(db, Documents, Documents);
                early.Started.Should().Be(1, "a disabled hint starts no further flush");
                db.Checkpoint();
            }
            using (var db = new LiteDatabase(file.Filename)) Verify(db, 2 * Documents);
        }

        [Fact]
        public void Writes_continue_while_an_early_flush_runs_and_the_checkpoint_barrier_waits_for_it()
        {
            using var file = new TempFile();
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var stages = new ConcurrentQueue<string>();
            var settings = Settings(file, () =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                return null;
            });
            settings.CheckpointStage = stages.Enqueue;
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                Insert(db, 0, Documents);
                entered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                // The writer does not wait for the running flush.
                Insert(db, Documents, 10);
                var checkpoint = Task.Run(() => db.Checkpoint());
                checkpoint.Wait(TimeSpan.FromMilliseconds(500)).Should().BeFalse("the WAL barrier waits for the running early flush");
                stages.Should().NotContain("data-page");
                release.Set();
                checkpoint.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                stages.Should().Contain("data-page");
            }
            using (var db = new LiteDatabase(file.Filename)) Verify(db, Documents + 10);
        }

        [Fact]
        public void Close_waits_for_a_running_flush_and_a_failure_is_reported_by_every_later_barrier()
        {
            using var file = new TempFile();
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var stream = new FileStream(file.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            stream.Write(new byte[4096], 0, 4096);
            var early = new WalEarlyFlush(stream, () =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                return new IOException("late failure");
            });
            early.Start();
            early.Started.Should().Be(0, "nothing starts before an interval was written");
            early.Written(WalEarlyFlush.Interval);
            early.Start();
            early.Started.Should().Be(1);
            entered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            early.Written(WalEarlyFlush.Interval);
            early.Start();
            early.Started.Should().Be(1, "one flush at a time");
            var close = Task.Run(early.Close);
            close.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("close waits for the running flush");
            release.Set();
            close.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            for (var barrier = 0; barrier < 2; barrier++)
            {
                Action drain = early.Drain;
                drain.Should().Throw<IOException>().WithInnerException<IOException>().WithMessage("late failure");
            }
            early.Written(WalEarlyFlush.Interval);
            early.Start();
            early.Started.Should().Be(1, "a failed hint starts nothing more");
        }

        [Fact]
        public void Small_batches_never_start_a_flush_however_many_bytes_they_add_up_to()
        {
            using var file = new TempFile();
            using var stream = new FileStream(file.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            var early = new WalEarlyFlush(stream);
            for (var batch = 0; batch < 64; batch++)
            {
                early.Written(WalEarlyFlush.Interval / 8);
                early.Start();
            }
            early.Started.Should().Be(0, "a stream of small commits never writes beside a flush");
            early.Written(WalEarlyFlush.Interval);
            early.Start();
            early.Started.Should().Be(1);
            early.Close();
        }

        [Fact]
        public void A_queued_flush_is_withdrawn_by_the_barrier_instead_of_awaited()
        {
            using var file = new TempFile();
            using var stream = new FileStream(file.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            var running = 0;
            var early = new WalEarlyFlush(stream, () =>
            {
                Interlocked.Exchange(ref running, 1);
                Thread.SpinWait(2000);
                Interlocked.Exchange(ref running, 0);
                return null;
            });
            // Drain right after Start: a queued flush is withdrawn, a running one is awaited. A
            // barrier never proceeds while the hook of a flush is still running.
            for (var i = 0; i < 200; i++)
            {
                early.Written(WalEarlyFlush.Interval);
                early.Start();
                early.Drain();
                Volatile.Read(ref running).Should().Be(0);
            }
            early.Close();
            early.Started.Should().BeGreaterThan(0);
        }

        [Theory]
        [InlineData(true, null)]
        [InlineData(false, null)]
        [InlineData(false, "secret")]
        public void Only_cache_only_direct_plain_wal_files_flush_early_and_only_on_windows(bool durable, string password)
        {
            using var file = new TempFile();
            var settings = new EngineSettings { Filename = file.Filename, DurableCommits = durable, Password = password };
            using var engine = new LiteEngine(settings);
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                Insert(db, 0, 3);
                var expected = !durable && password == null && RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                (EarlyFlush(engine) != null).Should().Be(expected);
                var raw = ((ChecksummedWalStream)Disk(engine).WalWriterLock).RawStream;
                if (raw is FileStream fileStream && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    fileStream.IsAsync.Should().Be(durable || password == null);
            }
        }

        private static EngineSettings Settings(TempFile file, Func<Exception> fault) => new EngineSettings
        {
            Filename = file.Filename,
            DurableCommits = false,
            ForceEarlyLogFlush = true,
            EarlyLogFlushFault = fault
        };

        private static void Insert(LiteDatabase db, int first, int count)
        {
            var filler = new string('x', 7000);
            db.GetCollection("docs").InsertBulk(Enumerable.Range(first, count)
                .Select(id => new BsonDocument { ["_id"] = id, ["filler"] = filler + id }));
        }

        private static void Verify(LiteDatabase db, int count)
        {
            var docs = db.GetCollection("docs");
            docs.Count().Should().Be(count);
            docs.FindAll().Select(doc => doc["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(0, count));
            docs.FindById(count - 1)["filler"].AsString.Should().EndWith((count - 1).ToString());
        }

        private static bool Describes(Exception error, string message)
        {
            for (var current = error; current != null; current = current.InnerException)
                if (current.Message.Contains(message)) return true;
            return false;
        }

        private static WalEarlyFlush EarlyFlush(LiteEngine engine)
        {
            var disk = Disk(engine);
            lock (disk.WalWriterLock) return ((ChecksummedWalStream)disk.WalWriterLock).EarlyFlush;
        }

        private static DiskService Disk(LiteEngine engine) => (DiskService)typeof(LiteEngine)
            .GetField("_disk", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
    }
}
#endif
