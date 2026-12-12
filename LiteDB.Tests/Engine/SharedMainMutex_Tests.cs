#if DEBUG || TESTING
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The bounded direct acquisition of the database mutex (mapped open validation): on Unix it
    /// also takes &lt;database&gt;-lock within the same budget. A peer holding the lock file through its
    /// own <see cref="SharedLockFile"/> models a process whose named mutex lives in another store.
    /// </summary>
    public class SharedMainMutex_Tests : IDisposable
    {
        private static readonly bool Windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-mainmutex-" + Guid.NewGuid().ToString("N"));

        public SharedMainMutex_Tests() => Directory.CreateDirectory(_directory);

        private string Filename => Path.Combine(_directory, "test.db");

        private bool MainFreeForAnotherThread()
        {
            using var mutex = SharedMutexFactory.Create(SharedMutexNameFactory.Create(this.Filename, SharedMutexNameStrategy.Default));
            var free = false;
            var probe = new Thread(() =>
            {
                try { free = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { free = true; }
                if (free) mutex.ReleaseMutex();
            });
            probe.Start();
            probe.Join();
            return free;
        }

        [Fact]
        public void Lock_file_held_by_another_domain_bounds_the_wait_and_gives_the_mutex_back()
        {
            if (Windows) return;
            var peer = new SharedLockFile(SharedLockFile.PathFor(this.Filename));
            using var main = new SharedMainMutex(new EngineSettings { Filename = this.Filename });
            peer.Enter(block: true).Should().BeTrue();
            try
            {
                var waited = Stopwatch.StartNew();
                new SharedLockFile(peer.Path).Enter(TimeSpan.FromMilliseconds(200)).Should().BeFalse();
                waited.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(150), "a bounded lock wait polls until its budget ends");

                waited.Restart();
                main.TryEnter(TimeSpan.FromMilliseconds(300), out var abandoned).Should().BeFalse("the other domain holds the lock file");
                abandoned.Should().BeFalse();
                waited.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(250), "the lock file gets the rest of the budget");
                waited.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
                this.MainFreeForAnotherThread().Should().BeTrue("a timed-out lock gives the named mutex back");
            }
            finally { peer.Exit(); }

            main.TryEnter(TimeSpan.FromSeconds(5), out _).Should().BeTrue();
            peer.Enter(block: false).Should().BeFalse("the owner holds the lock file with the mutex");
            this.MainFreeForAnotherThread().Should().BeFalse();
            main.Exit();
            peer.Enter(block: false).Should().BeTrue("release drops the lock file");
            peer.Exit();
            this.MainFreeForAnotherThread().Should().BeTrue();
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
