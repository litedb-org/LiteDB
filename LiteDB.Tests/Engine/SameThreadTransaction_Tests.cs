using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>Regression coverage for the Phase 3 same-thread write rule.</summary>
    [Collection("DirectProcessHost")]
    public class SameThreadTransaction_Tests
    {
        [Fact]
        public void Direct_peer_write_fails_immediately_with_the_same_thread_error()
        {
            using var file = new TempFile();
            using var owner = new LiteDatabase(file.Filename);
            using var peer = new LiteDatabase(file.Filename);
            owner.BeginTrans().Should().BeTrue();
            owner.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });

            var clock = Stopwatch.StartNew();
            var failure = Record.Exception(() => peer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 }));

            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
            failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.SAME_THREAD_TRANSACTION);
            owner.Rollback().Should().BeTrue();
        }

        [Fact]
        public void Legacy_shared_peer_write_fails_immediately_with_the_same_thread_error()
        {
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Connection = ConnectionType.Shared };
            using var owner = new LiteDatabase(settings);
            using var peer = new LiteDatabase(settings);
            owner.BeginTrans().Should().BeTrue();

            var clock = Stopwatch.StartNew();
            var failure = Record.Exception(() => peer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 }));

            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
            failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.SAME_THREAD_TRANSACTION);
            owner.Rollback().Should().BeTrue();
        }

        /// <summary>
        /// The two-file protocol, the only one of the netstandard2.0 build: the read needs the named mutex
        /// that this thread's transaction holds, so waiting (60 s before the fix) could never help.
        /// </summary>
        [Theory]
        [InlineData("count")]
        [InlineData("query")]
        [InlineData("userversion")]
        public void Legacy_shared_peer_read_fails_immediately_instead_of_waiting_for_its_own_thread(string read)
        {
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Connection = ConnectionType.Shared, SharedOneFile = false };
            using var owner = new LiteDatabase(settings);
            using var peer = new LiteDatabase(settings);
            owner.BeginTrans().Should().BeTrue();
            owner.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });

            var clock = Stopwatch.StartNew();
            var failure = Record.Exception(() =>
            {
                if (read == "count") peer.GetCollection("docs").Count();
                else if (read == "query") peer.GetCollection("docs").Query().ToList();
                else _ = peer.UserVersion;
            });

            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
            failure.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("transaction on this thread");

            // The refusal took nothing from the owner, and another thread still waits its turn.
            var other = Task.Run(() => peer.GetCollection("docs").Count());
            owner.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
            owner.Commit().Should().BeTrue();
            other.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            peer.GetCollection("docs").Count().Should().Be(2);
        }

        /// <summary>A helper that opens, reads and disposes its own connection gets its error without any wait.</summary>
        [Fact]
        public void Legacy_shared_peer_disposed_behind_its_own_threads_transaction_does_not_wait()
        {
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Connection = ConnectionType.Shared, SharedOneFile = false };
            using (var owner = new LiteDatabase(settings))
            {
                owner.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                owner.BeginTrans().Should().BeTrue();
                owner.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                var peer = new LiteDatabase(settings);
                Record.Exception(() => peer.GetCollection("docs").Count()).Should().BeOfType<InvalidOperationException>();

                var clock = Stopwatch.StartNew();
                peer.Dispose();

                clock.Elapsed.Should().BeLessThan(SharedEngine.DisposeCheckpointWait, "waiting for this thread cannot help");
                owner.Commit().Should().BeTrue();
            }
            using var reopened = new LiteDatabase(settings);
            reopened.GetCollection("docs").Count().Should().Be(2);
        }

        [Fact]
        public void Direct_foreign_thread_writer_waits_for_commit()
        {
            using var file = new TempFile();
            using var owner = new LiteDatabase(file.Filename);
            using var peer = new LiteDatabase(file.Filename);
            owner.BeginTrans().Should().BeTrue();
            owner.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });

            var write = Task.Run(() => peer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 }));
            Thread.Sleep(100);
            write.IsCompleted.Should().BeFalse();
            owner.Commit().Should().BeTrue();
            write.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            peer.GetCollection("docs").Count().Should().Be(2);
        }

        [Fact]
        public void Foreign_thread_writer_still_waits_and_succeeds_after_commit()
        {
            using var file = new TempFile();
            var settings = new ConnectionString
            {
                Filename = file.Filename,
                Connection = ConnectionType.Shared,
            };
            using var owner = new LiteDatabase(settings);
            using var peer = new LiteDatabase(settings);
            owner.BeginTrans().Should().BeTrue();
            owner.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });

            var write = Task.Run(() => peer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 }));
            Thread.Sleep(100);
            write.IsCompleted.Should().BeFalse();
            owner.Commit().Should().BeTrue();
            write.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            peer.GetCollection("docs").Count().Should().Be(2);
        }

#if NET8_0_OR_GREATER
        [OneFileFact]
        public void Mapped_shared_peer_write_fails_immediately_with_the_same_thread_error()
        {
            var directory = Path.Combine(SharedMappedDirectory.Root, "same-thread-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var filename = Path.Combine(directory, "mapped.db");
            var settings = new EngineSettings { Filename = filename, SharedOneFile = true };
            try
            {
                using var first = new SharedEngine(settings);
                using var second = new SharedEngine(settings);
                using var owner = new LiteDatabase(first, disposeOnClose: false);
                using var peer = new LiteDatabase(second, disposeOnClose: false);
                owner.BeginTrans().Should().BeTrue();

                var clock = Stopwatch.StartNew();
                var failure = Record.Exception(() => peer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 }));

                clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
                failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.SAME_THREAD_TRANSACTION);
                owner.Rollback().Should().BeTrue();
            }
            finally
            {
                try { WindowsFileRelease.DeleteDirectory(directory); }
                catch (DirectoryNotFoundException) { }
            }
        }

        [OneFileFact]
        public void Mapped_shared_foreign_thread_writer_waits_for_commit()
        {
            var directory = Path.Combine(SharedMappedDirectory.Root, "same-thread-foreign-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var filename = Path.Combine(directory, "mapped.db");
                using var first = new SharedEngine(new EngineSettings { Filename = filename, SharedOneFile = true });
                using var second = new SharedEngine(new EngineSettings
                {
                    Filename = filename,
                    SharedOneFile = true,
                });
                using var owner = new LiteDatabase(first, disposeOnClose: false);
                using var peer = new LiteDatabase(second, disposeOnClose: false);
                owner.BeginTrans().Should().BeTrue();

                var write = Task.Run(() => peer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 }));
                Thread.Sleep(100);
                write.IsCompleted.Should().BeFalse();
                owner.Commit().Should().BeTrue();
                write.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            }
            finally
            {
                try { WindowsFileRelease.DeleteDirectory(directory); }
                catch (DirectoryNotFoundException) { }
            }
        }

#endif
    }
}
