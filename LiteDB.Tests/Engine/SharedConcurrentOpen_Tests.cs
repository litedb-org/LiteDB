#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using LiteDB.Internals;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Concurrent Shared connections must never take the process down. On .NET 8/9
    /// macOS, DriveInfo.GetDrives() reaches libc getmntinfo(3), whose process-static
    /// buffer turns concurrent calls into a fatal AccessViolationException
    /// (dotnet/runtime#122637); the volume policy used it when each connection first
    /// attached coordination (its second operation), under that database's mutex, so
    /// connections to different databases raced. The race is widest on a process's
    /// first concurrent calls, so each round is a fresh child process whose threads
    /// each use their own database and start behind one barrier.
    /// </summary>
    public class SharedConcurrentOpen_Tests
    {
        private const string Shape = "16:750"; // threads : milliseconds of repeated connections
        private readonly ITestOutputHelper _output;

        public SharedConcurrentOpen_Tests(ITestOutputHelper output) => _output = output;

        [Fact]
        public async Task Concurrent_shared_connections_in_fresh_processes_never_crash()
        {
            var directory = Path.Combine(Path.GetTempPath(), "litedb-concurrent-open-" + Guid.NewGuid().ToString("N"));
            try
            {
                var clock = Stopwatch.StartNew();
                var children = 0;
                while (children < 8 || (children < 30 && clock.Elapsed < TimeSpan.FromSeconds(15)))
                {
                    // Expect reports the child's stderr (the fatal stack) when it dies before "done".
                    using var child = new MvccProcess("concurrent-open", Path.Combine(directory, "round-" + children), null, Shape);
                    await child.Expect("done");
                    await child.Finish();
                    children++;
                }
                _output.WriteLine($"{children} fresh processes x {Shape} survived on {RuntimeInformation.OSDescription} " +
                    $"{RuntimeInformation.ProcessArchitecture} .NET {Environment.Version}");
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) await this.ReportPreFixControl(directory);
            }
            finally
            {
                if (Directory.Exists(directory)) WindowsFileRelease.DeleteDirectory(directory);
            }
        }

        // Report-only evidence that this runner reproduces the hazard the guard above
        // protects against: the identical stress shape, but each thread runs the
        // pre-fix volume probe (DriveInfo.GetDrives()) instead of a LiteDB connection.
        // A runtime with dotnet/runtime#122637 is expected to survive every round.
        private async Task ReportPreFixControl(string directory)
        {
            var crashed = 0;
            string first = null;
            const int rounds = 8;
            for (var i = 0; i < rounds; i++)
            {
                using var child = new MvccProcess("concurrent-mounts-control", Path.Combine(directory, "control-" + i), null, Shape);
                try
                {
                    await child.Expect("done");
                    await child.Finish();
                }
                catch (Exception error)
                {
                    crashed++;
                    first ??= error.Message.Split('\n')[0];
                }
            }
            _output.WriteLine($"pre-fix control (DriveInfo.GetDrives under the same shape): {crashed}/{rounds} children died" +
                (first == null ? "" : "; first: " + first));
        }
    }
}
#endif
