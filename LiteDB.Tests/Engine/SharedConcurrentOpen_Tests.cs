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
        // Per round, for "done" and again for the exit. A round takes about 2 s. Hosted Windows
        // runners freeze a child's file I/O for tens of seconds at times: a single-threaded
        // Direct seed with no Shared code stalled past 20 s on x64 and x86 within the same
        // minute on separate runners, and one phase-3 round took 39.9 s and completed.
        // This test asserts that no child crashes; a stall beyond this budget still fails it,
        // and one round stalling in either wait keeps the test within the 120 s blame hang limit.
        private static readonly TimeSpan RoundBudget = TimeSpan.FromSeconds(60);
        private readonly ITestOutputHelper _output;

        public SharedConcurrentOpen_Tests(ITestOutputHelper output) => _output = output;

        [Fact]
        public async Task Concurrent_shared_connections_in_fresh_processes_never_crash()
        {
            var directory = Path.Combine(Path.GetTempPath(), "litedb-concurrent-open-" + Guid.NewGuid().ToString("N"));
            var rounds = new System.Collections.Generic.List<long>();
            try
            {
                var clock = Stopwatch.StartNew();
                var children = 0;
                while (children < 8 || (children < 30 && clock.Elapsed < TimeSpan.FromSeconds(15)))
                {
                    // Expect reports the child's stderr when it dies before "done" (the fatal
                    // stack) or stalls past its budget (the child's watchdog: each thread's stage).
                    var round = Stopwatch.StartNew();
                    using var child = new MvccProcess("concurrent-open", Path.Combine(directory, "round-" + children), null, Shape);
                    try { await child.Expect("done", RoundBudget); }
                    catch (TimeoutException error) { throw Stalled(child, children, error); }
                    await child.Finish(timeout: RoundBudget);
                    rounds.Add(round.ElapsedMilliseconds);
                    children++;
                }
                _output.WriteLine($"{children} fresh processes x {Shape} survived on {RuntimeInformation.OSDescription} " +
                    $"{RuntimeInformation.ProcessArchitecture} .NET {Environment.Version}");
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) await this.ReportPreFixControl(directory);
            }
            finally
            {
                // Round times tell a uniformly slow runner from one stalled round.
                _output.WriteLine("completed rounds (ms): " + string.Join(", ", rounds));
                if (Directory.Exists(directory)) WindowsFileRelease.DeleteDirectory(directory);
            }
        }

        // A stalled child is still alive here: dump it where CI configures ProcDump
        // (the diagnostics directory is uploaded as an artifact) before Dispose kills it.
        private static Exception Stalled(MvccProcess child, int round, TimeoutException error)
        {
            var diagnostics = Environment.GetEnvironmentVariable("LITEDB_SHARED_DIAGNOSTICS");
            var dump = diagnostics == null ? null : SharedWorkerProcessDump.CaptureProcess(child.ProcessId,
                Path.Combine(diagnostics, "concurrent-open-" + Guid.NewGuid().ToString("N")));
            return new TimeoutException($"round {round} stalled. {error.Message}" +
                (dump == null ? "" : Environment.NewLine + "Child dump:" + Environment.NewLine + dump), error);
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
