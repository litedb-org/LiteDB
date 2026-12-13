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

        // The lease-file path: its pins end after their idle limit. A one-file core keeps its tenure
        // (main and the lock file) while idle; SharedOneFileLockFileSites_Tests and
        // SharedOneFileMutexStoreProcess_Tests cover that path.
        private SharedEngine Open(SharedMutexNameStrategy strategy = SharedMutexNameStrategy.Default) =>
            new SharedEngine(new EngineSettings { Filename = this.Filename, SharedMutexNameStrategy = strategy, SharedOneFile = false });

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

        [Fact]
        public void A_concurrent_creator_that_wins_is_accepted_even_when_our_create_is_denied()
        {
            if (Windows) return;
            var path = this.Filename + "-lock";
            // fs.protected_regular refuses O_CREAT on another account's file in a sticky
            // world-writable directory; the existing file is then opened without O_CREAT.
            var lockFile = new SharedLockFile(path, p =>
            {
                File.WriteAllBytes(p, new byte[0]);
                throw new UnauthorizedAccessException("modeled protected_regular refusal");
            });

            lockFile.Enter(block: false).Should().BeTrue();
            new SharedLockFile(path).Enter(block: false).Should().BeFalse();
            lockFile.Exit();
        }

        [Fact]
        public void A_denied_create_without_any_file_is_refused_with_its_requirement()
        {
            if (Windows) return;
            var path = this.Filename + "-lock";
            var lockFile = new SharedLockFile(path, _ => throw new UnauthorizedAccessException("denied"));

            Action enter = () => lockFile.Enter(block: true);

            enter.Should().Throw<IOException>().Which.Message.Should().Contain(path).And.Contain("create")
                .And.Contain("Pre-create '" + path + "'").And.Contain("readable by every account").And.Contain("create rights");
            lockFile.IsHeld.Should().BeFalse();
        }

        // A read-only mount (EROFS) is the other permission failure the read-only fallback accepts
        // (DatabaseLockFile.IsPermissionFailure). .NET raises it as an IOException whose HResult is
        // the errno. Its refusal names the remedy that works on such a mount; other I/O errors keep
        // the generic requirement.
        [Fact]
        public void A_create_refused_by_a_read_only_file_system_names_the_remedy()
        {
            if (Windows) return;
            var path = this.Filename + "-lock";
            var lockFile = new SharedLockFile(path, p => throw new IOException("Read-only file system : '" + p + "'", 30));

            Action enter = () => lockFile.Enter(block: true);

            var message = enter.Should().Throw<IOException>().Which.Message;
            message.Should().Contain("read-only file system").And.Contain("Pre-create '" + path + "'")
                .And.Contain("before mounting it read-only").And.Contain("mount it writable");
            lockFile.IsHeld.Should().BeFalse();
            File.Exists(path).Should().BeFalse();

            var failing = new SharedLockFile(path, p => throw new IOException("Input/output error : '" + p + "'", 5));
            Action other = () => failing.Enter(block: true);
            other.Should().Throw<IOException>().Which.Message.Should().Contain("could not be created").And.NotContain("Pre-create");
        }

        [Fact]
        public void The_remedy_names_a_lock_path_that_contains_an_apostrophe()
        {
            if (Windows) return;
            var directory = Path.Combine(_directory, "it's here");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "test.db-lock");
            var lockFile = new SharedLockFile(path, _ => throw new UnauthorizedAccessException("denied"));

            Action enter = () => lockFile.Enter(block: true);

            PreCreatePath(enter.Should().Throw<IOException>().Which.Message).Should().Be(path);
            lockFile.IsHeld.Should().BeFalse();
        }

        [Fact]
        public void A_read_only_open_without_create_rights_needs_a_pre_created_lock_file()
        {
            if (Windows) return;
#if NET8_0_OR_GREATER
            var lockPath = this.Filename + "-lock";
            using (var writer = new LiteDatabase(new ConnectionString { Filename = this.Filename, Connection = ConnectionType.Shared }))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            }
            File.Delete(lockPath);
            var writable = File.GetUnixFileMode(_directory);
            var readOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            int ReadOnlyCount()
            {
                using var reader = new LiteDatabase(new ConnectionString
                {
                    Filename = this.Filename, Connection = ConnectionType.Shared, ReadOnly = true
                });
                return reader.GetCollection("docs").Count();
            }

            File.SetUnixFileMode(_directory, readOnlyDirectory);
            try
            {
                if (CanCreate(Path.Combine(_directory, "probe"))) return; // root ignores the mode; nothing to model

                Action open = () => ReadOnlyCount();
                var message = open.Should().Throw<IOException>().Which.Message;
                message.Should().Contain("readable by every account").And.Contain("create rights");
                File.Exists(lockPath).Should().BeFalse();
                // The message may spell the directory through its resolved path (macOS
                // /var is a symlink to /private/var); it must name this lock file.
                var remedy = PreCreatePath(message);
                Path.GetFileName(remedy).Should().Be(Path.GetFileName(lockPath));

                // The remedy, followed as written: an empty lock file the reading account can only read.
                File.SetUnixFileMode(_directory, writable);
                File.WriteAllBytes(remedy, new byte[0]);
                File.SetUnixFileMode(remedy, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                File.SetUnixFileMode(_directory, readOnlyDirectory);
                File.Exists(lockPath).Should().BeTrue("the message names the lock file beside the database");

                ReadOnlyCount().Should().Be(1);
                ReadOnlyCount().Should().Be(1, "the lock file stays usable for the next read-only open");
                new FileInfo(lockPath).Length.Should().Be(0);
            }
            finally
            {
                File.SetUnixFileMode(_directory, writable);
            }
#endif
        }

        [Fact]
        public void Dispose_skips_its_checkpoint_but_completes_when_the_lock_file_is_unusable()
        {
            if (Windows) return;
            var lockPath = this.Filename + "-lock";
            var log = FileHelper.GetLogFile(this.Filename);
            var engine = this.Open();
            engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            new FileInfo(log).Length.Should().BeGreaterThan(0, "operations close below the checkpoint threshold");
            WaitUntilIdle(lockPath);
#if NET8_0_OR_GREATER
            File.SetUnixFileMode(lockPath, UnixFileMode.None);
            try
            {
                if (CanOpen(lockPath)) return; // root ignores the mode; nothing to model
                Action dispose = engine.Dispose;

                dispose.Should().NotThrow("disposal's checkpoint is best effort");
                new FileInfo(log).Length.Should().BeGreaterThan(0, "no checkpoint ran without exclusion");
                Action again = engine.Dispose;
                again.Should().NotThrow();
            }
            finally
            {
                File.SetUnixFileMode(lockPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
#else
            engine.Dispose();
#endif
            using var reopened = this.Open();
            reopened.Query("docs", new Query()).ToEnumerable().Count().Should().Be(1);
        }

        private static void WaitUntilIdle(string lockPath)
        {
            var peer = new SharedLockFile(lockPath);
            var deadline = DateTime.UtcNow + Prompt;
            while (!peer.Enter(block: false))
            {
                DateTime.UtcNow.Should().BeBefore(deadline, "the connection's pin ends after its idle limit");
                System.Threading.Thread.Sleep(10);
            }
            peer.Exit();
        }

        private static string PreCreatePath(string message)
        {
            // Delimit by the surrounding text, not the first quote: a path may contain an apostrophe.
            const string prefix = "Pre-create '";
            const string suffix = "' as an empty file";
            var start = message.IndexOf(prefix, StringComparison.Ordinal);
            start.Should().BeGreaterOrEqualTo(0, "the message names the lock file to pre-create: {0}", message);
            start += prefix.Length;
            var end = message.IndexOf(suffix, start, StringComparison.Ordinal);
            end.Should().BeGreaterThan(start, "the named path is quoted: {0}", message);
            return message.Substring(start, end - start);
        }

        private static bool CanCreate(string path)
        {
            try { File.WriteAllBytes(path, new byte[0]); File.Delete(path); return true; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool CanOpen(string path)
        {
            try { using (File.OpenRead(path)) return true; }
            catch (UnauthorizedAccessException) { return false; }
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
