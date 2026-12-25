#if !NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Tests;
using LiteDB.Client.Shared;

namespace LiteDB.Internals
{
    internal sealed class MvccProcess : IDisposable
    {
        private readonly Process _process;
        private readonly Task<string> _errors;
        private readonly System.Text.StringBuilder _errorsSoFar = new System.Text.StringBuilder();
        private readonly Stopwatch _age = Stopwatch.StartNew();
        private readonly string _filename;
        private readonly HashSet<string> _existingReaders;
        private readonly HashSet<string> _childReaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal MvccProcess(string mode, string filename, string password, string value = null, bool disableFileLocking = false, bool disableMappedReads = false,
            string testingHook = null, bool? truncateWithPeers = null, string mutexStore = null, IReadOnlyDictionary<string, string> environment = null)
        {
            _filename = filename;
            _existingReaders = new HashSet<string>(ReaderFiles(), StringComparer.OrdinalIgnoreCase);
            // Use the host beside the runtime executing this test, including
            // isolated CI installations and Windows x86. PATH may select x64
            // or a newer major runtime even when the parent guard is correct.
            var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
            var host = Path.Combine(runtime.Parent.Parent.Parent.FullName,
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "dotnet.exe" : "dotnet");
            var probeDirectory = Path.Combine(AppContext.BaseDirectory, "mvcc-probe");
            var selfContained = File.Exists(Path.Combine(probeDirectory, "System.Private.CoreLib.dll"));
            if (selfContained)
                host = Path.Combine(probeDirectory, RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? "SharedMutexHarness.exe" : "SharedMutexHarness");
            var start = new ProcessStartInfo(host)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.Environment["DOTNET_ROLL_FORWARD"] = "Disable";
            if (disableFileLocking) start.Environment["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1";
            if (disableMappedReads) start.Environment["LITEDB_DISABLE_SHARED_MAPPED_READS"] = "1";
            if (truncateWithPeers.HasValue) start.Environment["LITEDB_TEST_TRUNCATE_WITH_PEERS"] = truncateWithPeers.Value ? "1" : "0";
            if (mutexStore != null)
            {
                // Serviced runtimes (8.0.32, 9.0.21, 10.0.13, 11) keep user-scoped named
                // mutexes under $TMPDIR (macOS) or $XDG_RUNTIME_DIR: separate stores split them.
                start.Environment["XDG_RUNTIME_DIR"] = mutexStore;
                start.Environment["TMPDIR"] = mutexStore + "/";
            }
            if (environment != null) foreach (var variable in environment) start.Environment[variable.Key] = variable.Value;
            start.Environment["LITEDB_MVCC_RUNTIME"] = Environment.Version.ToString();
            start.Environment["LITEDB_MVCC_ARCHITECTURE"] = RuntimeInformation.ProcessArchitecture.ToString();
            if (!selfContained)
            {
                start.ArgumentList.Add("--fx-version");
                start.ArgumentList.Add(Environment.Version.ToString());
                start.ArgumentList.Add(Path.Combine(probeDirectory, "SharedMutexHarness.dll"));
            }
            foreach (var arg in new[] { "mvcc", mode, filename, password ?? "-" }) start.ArgumentList.Add(arg);
            if (value != null) start.ArgumentList.Add(value);
            if (testingHook != null) start.ArgumentList.Add(testingHook);
            _process = Process.Start(start);
            _errors = this.PumpErrors(_process.StandardError);
        }

        // Like ReadToEndAsync, but what arrived so far stays readable while the child
        // is still running, so a timed-out wait can report it.
        private async Task<string> PumpErrors(StreamReader reader)
        {
            var buffer = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
                lock (_errorsSoFar) _errorsSoFar.Append(buffer, 0, read);
            lock (_errorsSoFar) return _errorsSoFar.ToString();
        }

        private async Task<string> ReadLineWithin(TimeSpan timeout, string waitingFor)
        {
            var pending = _process.StandardOutput.ReadLineAsync();
            try { return await pending.WaitAsync(timeout); }
            catch (TimeoutException error)
            {
                string errors;
                const int tail = 16384;
                lock (_errorsSoFar) errors = _errorsSoFar.Length <= tail ? _errorsSoFar.ToString()
                    : "..." + _errorsSoFar.ToString(_errorsSoFar.Length - tail, tail);
                throw new TimeoutException($"child {_process.Id} wrote no {waitingFor} within {timeout.TotalSeconds:F0} s " +
                    $"(child age {_age.ElapsedMilliseconds} ms, exited={_process.HasExited}); stderr so far:\n{errors}", error);
            }
        }

        internal int ProcessId => _process.Id;

        /// <summary>The child's exit code and everything it wrote to stderr, once it has exited.</summary>
        internal async Task<(int ExitCode, string Errors)> Exited(TimeSpan timeout)
        {
            await _process.WaitForExitAsync().WaitAsync(timeout);
            return (_process.ExitCode, await _errors);
        }

        internal async Task Expect(string expected, TimeSpan? timeout = null)
        {
            var line = await this.ReadLineWithin(timeout ?? TimeSpan.FromSeconds(20), "\"" + expected + "\"");
            if (line == null) throw new Exception(await _errors);
            line.Should().Be(expected);
            // These barriers precede starting a peer. Remember newly created child-private
            // leases so a kill can settle them even when another participant keeps the DB open.
            foreach (var path in ReaderFiles())
                if (!_existingReaders.Contains(path)) _childReaders.Add(path);
        }

        /// <summary>Next output line; include child stderr if its output closes unexpectedly.</summary>
        internal async Task<string> ReadLine(TimeSpan timeout)
        {
            var line = await this.ReadLineWithin(timeout, "line");
            if (line == null) throw new Exception(await _errors);
            return line;
        }

        internal void Send(string command) => _process.StandardInput.WriteLine(command);

        internal async Task Finish(bool release = false, TimeSpan? timeout = null)
        {
            if (release) _process.StandardInput.WriteLine("continue");
            await _process.WaitForExitAsync().WaitAsync(timeout ?? TimeSpan.FromSeconds(20));
            _process.ExitCode.Should().Be(0, await _errors);
        }

        internal async Task Kill(bool sharedFilesRemainOpen = false)
        {
            var paths = ReleaseFiles(sharedFilesRemainOpen);
            await ChildProcessTermination.KillAsync(_process, paths);
        }

        private string[] ReaderFiles()
        {
            if (!WindowsFileRelease.IsWindows) return Array.Empty<string>();
            try { return Directory.GetFiles(_filename + "-readers"); }
            catch (DirectoryNotFoundException) { return Array.Empty<string>(); }
        }

        private string[] ReleaseFiles(bool sharedFilesRemainOpen)
        {
            if (!WindowsFileRelease.IsWindows) return Array.Empty<string>();
            // Shared data/control files cannot be opened exclusively while an intentional
            // parent/peer survives. In those scenarios probe only the child's private leases.
            if (sharedFilesRemainOpen) return _childReaders.ToArray();
            var controls = new[] { _filename + "-shared-live", _filename + "-shared-state", _filename + "-shared-disabled" };
            var paths = new List<string> { _filename, FileHelper.GetLogFile(_filename), _filename + "-shm" };
            paths.AddRange(controls);
            paths.AddRange(ReaderFiles());
            foreach (var control in controls)
            {
                // CreateName only computes a name. Use its database-specific prefix so an
                // interrupted publication's open temporary is probed without touching peers.
                var temporary = SharedCoordinationTemporaryFiles.CreateName(control);
                var name = Path.GetFileName(temporary);
                paths.AddRange(Directory.GetFiles(Path.GetDirectoryName(temporary),
                    name.Substring(0, name.LastIndexOf('-') + 1) + "*"));
            }
            return paths.ToArray();
        }

        internal static async Task Run(string mode, string filename, string password, string value = null,
            IReadOnlyDictionary<string, string> environment = null)
        {
            using var process = new MvccProcess(mode, filename, password, value, environment: environment);
            await process.Expect("done");
            await process.Finish();
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    // Failure cleanup can run while parent/peer participants are still alive.
                    var paths = ReleaseFiles(sharedFilesRemainOpen: true);
                    ChildProcessTermination.Kill(_process, paths, 10000, entireProcessTree: true);
                }
            }
            finally { _process.Dispose(); }
        }
    }
}
#endif
