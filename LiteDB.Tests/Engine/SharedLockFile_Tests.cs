#if DEBUG || TESTING
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// B1-14-2: on Unix a .NET named mutex is one object only among processes sharing the
    /// runtime's backing directory (.NET 8.0.32/9.0.21/10.0.13/11 scope it per user; private
    /// /tmp containers never share it). Shared mode therefore also takes an exclusive flock
    /// on &lt;database&gt;-lock with every acquisition of the database mutex. Two connections
    /// whose named mutexes differ (here: different mutex name strategies, the in-process
    /// equivalent of two mutex domains) must still exclude each other.
    /// </summary>
    public class SharedLockFile_Tests : IDisposable
    {
        private static readonly TimeSpan Blocked = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(10);
        private static readonly bool Windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-lockfile-" + Guid.NewGuid().ToString("N"));

        public SharedLockFile_Tests() => Directory.CreateDirectory(_directory);

        private string Filename => Path.Combine(_directory, "test.db");

        private SharedEngine Open(SharedMutexNameStrategy strategy = SharedMutexNameStrategy.Default) =>
            new SharedEngine(new EngineSettings { Filename = this.Filename, SharedMutexNameStrategy = strategy });

        [Fact]
        public void Unix_file_databases_use_a_lock_file_and_windows_keeps_the_machine_wide_mutex()
        {
            var lockFile = SharedLockFile.For(this.Filename, customStreams: false);
            if (Windows)
            {
                lockFile.Should().BeNull("Windows creates Global\\ named mutexes with a world ACL");
                return;
            }
            lockFile.Should().NotBeNull();
            lockFile.Path.Should().Be(this.Filename + "-lock");
            SharedLockFile.For(this.Filename, customStreams: true).Should().BeNull();
            SharedLockFile.For(":memory:", customStreams: false).Should().BeNull();
        }

        [Fact]
        public void Mutex_ownership_holds_the_lock_file_until_release()
        {
            if (Windows) return;
            using var engine = this.Open();
            engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            File.Exists(this.Filename + "-lock").Should().BeTrue();
            var peer = new SharedLockFile(this.Filename + "-lock");

            engine.BeginTrans().Should().BeTrue();
            engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
            peer.Enter(block: false).Should().BeFalse("the transaction owns the database mutex");

            engine.Commit().Should().BeTrue();
            // A pin may keep the mutex for its idle limit after the commit; then it must let go.
            var deadline = DateTime.UtcNow + Prompt;
            while (!peer.Enter(block: false))
            {
                DateTime.UtcNow.Should().BeBefore(deadline, "the commit ends the ownership");
                System.Threading.Thread.Sleep(10);
            }
            peer.Exit();
        }

        [Fact]
        public void Connections_with_different_named_mutexes_still_exclude_each_other()
        {
            if (Windows) return;
            using var first = this.Open(SharedMutexNameStrategy.Default);
            using var second = this.Open(SharedMutexNameStrategy.Sha1Hash);
            first.Insert("docs", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);

            first.BeginTrans().Should().BeTrue();
            first.Insert("docs", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
            var write = Task.Run(() => second.Insert("docs", new[] { new BsonDocument { ["_id"] = 3 } }, BsonAutoId.Int32));
            write.Wait(Blocked).Should().BeFalse("another connection's transaction owns the database");

            first.Commit().Should().BeTrue();
            write.Wait(Prompt).Should().BeTrue();
            write.Result.Should().Be(1);
            second.Query("docs", new Query()).ToEnumerable().Select(d => d["_id"].AsInt32)
                .Should().BeEquivalentTo(new[] { 1, 2, 3 });
        }

        [Fact]
        public void A_holder_in_another_mutex_domain_blocks_operations_until_it_releases()
        {
            if (Windows) return;
            using var engine = this.Open();
            engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            var peer = new SharedLockFile(this.Filename + "-lock");
            peer.Enter(block: true).Should().BeTrue();

            var read = Task.Run(() => engine.Query("docs", new Query()).ToEnumerable().Count());
            read.Wait(Blocked).Should().BeFalse("a process with another named mutex holds the lock");

            peer.Exit();
            read.Wait(Prompt).Should().BeTrue();
            read.Result.Should().Be(1);
        }

        [Fact]
        public void Lock_file_counts_recursion_and_is_shared_read_only()
        {
            if (Windows) return;
            var path = this.Filename + "-lock";
            var owner = new SharedLockFile(path);
            var peer = new SharedLockFile(path);

            owner.Enter(block: true).Should().BeTrue();
            owner.Enter(block: false).Should().BeTrue("a recursion of the same owner keeps the lock");
            owner.Exit();
            peer.Enter(block: false).Should().BeFalse();
            owner.Exit();
            owner.IsHeld.Should().BeFalse();
#if NET8_0_OR_GREATER
            // Another account typically gets a 0644 file it cannot write; flock needs read access only.
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
#endif
            peer.Enter(block: false).Should().BeTrue();
            peer.Exit();
        }

        [Fact]
        public void An_unusable_lock_file_is_refused_with_its_requirement()
        {
            if (Windows) return;
            var path = Path.Combine(_directory, "missing", "test.db-lock");
            var lockFile = new SharedLockFile(path);

            Action enter = () => lockFile.Enter(block: true);

            enter.Should().Throw<IOException>().Which.Message.Should().Contain(path).And.Contain("flock");
            lockFile.IsHeld.Should().BeFalse();
        }

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
#endif
