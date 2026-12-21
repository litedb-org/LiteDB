#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// B1-14-1 follow-up: the WAL (<c>-log</c>), coordination file (<c>-shm</c>) and main-mutex lock
    /// file (<c>-lock</c>) must be the same files for every participant. A per-container file bind of
    /// a sidecar gives one authority two WALs (a checkpoint on one side drops the other side's
    /// commits) or two unfenced writers. Each participant now refuses when its own view of a sidecar
    /// is a separate file mount: at authority open, and again whenever it opens or creates the WAL.
    /// Seam tests redirect the statx answer in a child; the real tests bind-mount a file over the
    /// sidecar in a private mount namespace (sudo unshare -m), next to a live participant.
    /// </summary>
    public class SharedSidecarMount_Tests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-sidecar-mount-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        /// <summary>The sidecar's path; the WAL is <c>test-log.db</c>.</summary>
        private string Sidecar(string suffix) => suffix == "-log" ? FileHelper.GetLogFile(this.Filename) : this.Filename + suffix;

        public SharedSidecarMount_Tests(ITestOutputHelper output)
        {
            _output = output;
            Directory.CreateDirectory(_directory);
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = this.Filename }));
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
        }

        /// <summary>A live participant whose acknowledged row 2 exists only in the WAL.</summary>
        private (SharedEngine Engine, LiteDatabase Db) Holder()
        {
            var engine = new SharedEngine(new EngineSettings { Filename = this.Filename, SharedOneFile = true, SharedLinger = 0 });
            var db = new LiteDatabase(engine, disposeOnClose: false);
            db.Pragma(Pragmas.CHECKPOINT, 0);
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
            File.Exists(this.Sidecar("-log")).Should().BeTrue("row 2 is a WAL-only commit");
            File.Exists(this.Filename + "-shm").Should().BeTrue();
            return (engine, db);
        }

        private void VerifyRows(params int[] expected)
        {
            using var engine = new SharedEngine(new EngineSettings { Filename = this.Filename, SharedOneFile = true, SharedLinger = 0 });
            engine.Query("docs", new Query()).ToEnumerable().Select(d => d["_id"].AsInt32).Should().BeEquivalentTo(expected);
        }

        private static async Task<string> Child(string mode, string filename, string variant)
        {
            using var child = new MvccProcess(mode, filename, null, variant);
            var line = await child.ReadLine(TimeSpan.FromSeconds(30));
            await child.Expect("done");
            await child.Finish();
            return line;
        }

        [SidecarMountTheory]
        [InlineData("-log")]
        [InlineData("-lock")]
        [InlineData("-shm")]
        public async Task Process_whose_sidecar_is_a_separate_file_mount_is_refused(string sidecar)
        {
            var (engine, db) = this.Holder();
            using (engine)
            using (db)
            {
                var refused = await Child("sidecar-mount-open", this.Filename, sidecar);
                refused.Should().StartWith("refused: ").And.Contain("sidecar split").And.Contain(this.Sidecar(sidecar));
                (await Child("sidecar-mount-open", this.Filename, "none")).Should().Be("opened 1,2",
                    "a participant with the common sidecars still joins and sees the WAL-only commit (positive control)");
            }
            this.VerifyRows(1, 2);
        }

        [SidecarMountFact]
        public async Task Wal_created_under_the_authority_is_checked_when_it_is_created()
        {
            File.Exists(this.Sidecar("-log")).Should().BeFalse("a clean close checkpointed and removed the WAL");
            using var child = new MvccProcess("sidecar-mount-late-log", this.Filename, null, "-log");
            (await child.ReadLine(TimeSpan.FromSeconds(30))).Should().Be("attached 1 wal=False",
                "the authority attached while no WAL existed to inspect");
            (await child.ReadLine(TimeSpan.FromSeconds(30))).Should().StartWith("refused: ").And.Contain("sidecar split",
                "creating the WAL for the first write inspects it");
            await child.Expect("done");
            await child.Finish();
            this.VerifyRows(1);
        }

        [RealNamespaceTheory]
        [InlineData("-log")]
        [InlineData("-lock")]
        [InlineData("-shm")]
        public async Task Real_mount_namespace_with_its_own_sidecar_is_refused(string sidecar)
        {
            var (engine, db) = this.Holder();
            using (engine)
            using (db)
            {
                var other = Path.Combine(_directory, "other" + sidecar);
                File.WriteAllBytes(other, Array.Empty<byte>());
                var line = await RealNamespace.Run(this.Sidecar(sidecar), other, this.Filename, _output);
                // -shm is also refused by the coordination binding; the mount check runs first.
                line.Should().StartWith("refused: ").And.Match(text => text.Contains("sidecar split") || text.Contains("coordination split"));
                new FileInfo(other).Length.Should().Be(0, "the refused process wrote nothing through its own sidecar");
            }
            this.VerifyRows(1, 2);
        }

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // The sidecar mount check runs on Linux only (SharedSidecarMounts: mount namespaces exist only
    // there), so the seam tests that expect its refusal run only where it runs.
    public sealed class SidecarMountFactAttribute : FactAttribute
    {
        public SidecarMountFactAttribute() { Skip = SidecarMountPlatform.Reason; }
    }

    public sealed class SidecarMountTheoryAttribute : TheoryAttribute
    {
        public SidecarMountTheoryAttribute() { Skip = SidecarMountPlatform.Reason; }
    }

    internal static class SidecarMountPlatform
    {
        internal static string Reason => OneFileTestPlatform.Reason ??
            (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? null : "The Shared sidecar mount check is Linux only.");
    }

    public sealed class RealNamespaceTheoryAttribute : TheoryAttribute
    {
        public RealNamespaceTheoryAttribute() { Skip = RealNamespace.Reason; }
    }

    /// <summary>
    /// A child in a private mount namespace (sudo unshare -m) with a file bind-mounted over one
    /// sidecar, dropped back to this user (setpriv) to run the harness. Nothing leaves the namespace.
    /// </summary>
    internal static class RealNamespace
    {
        private static readonly Lazy<string> _reason = new Lazy<string>(Probe);
        internal static string Reason => _reason.Value;

        private static string Probe()
        {
            if (OneFileTestPlatform.Reason != null) return OneFileTestPlatform.Reason;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return "Mount namespaces are Linux only.";
            if (Succeeds("sudo", "-n", "sh", "-c", "command -v unshare && command -v setpriv && command -v mount")) return null;
            // Hosted Linux runners have passwordless sudo: there the test must run, never skip.
            return Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" ? null :
                "Needs passwordless sudo with unshare, setpriv and mount (hosted Linux CI provides them).";
        }

        private static bool Succeeds(string file, params string[] args)
        {
            try
            {
                var start = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var process = Process.Start(start);
                if (!process.WaitForExit(10000)) { process.Kill(); return false; }
                return process.ExitCode == 0;
            }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

        private static string Id(string field) => File.ReadLines("/proc/self/status")
            .First(line => line.StartsWith(field + ":", StringComparison.Ordinal)).Split('\t')[1];

        internal static async Task<string> Run(string target, string source, string filename, ITestOutputHelper output)
        {
            var probe = Path.Combine(AppContext.BaseDirectory, "mvcc-probe");
            var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
            // A published (self-contained) test host ships a self-contained child and has no dotnet host.
            var child = File.Exists(Path.Combine(probe, "System.Private.CoreLib.dll"))
                ? new[] { Path.Combine(probe, "SharedMutexHarness") }
                : new[] { Path.Combine(runtime.Parent.Parent.Parent.FullName, "dotnet"), "--fx-version", Environment.Version.ToString(),
                    Path.Combine(probe, "SharedMutexHarness.dll") };
            // $1..$8 configure the namespace; the remaining arguments are the child's command line.
            const string script = "mount --bind \"$1\" \"$2\" && uid=\"$3\" gid=\"$4\" home=\"$5\" xdg=\"$6\" tmp=\"$7\" version=\"$8\" && " +
                "shift 8 && exec setpriv --reuid=\"$uid\" --regid=\"$gid\" --init-groups " +
                "env HOME=\"$home\" XDG_RUNTIME_DIR=\"$xdg\" TMPDIR=\"$tmp\" DOTNET_ROLL_FORWARD=Disable " +
                "LITEDB_MVCC_RUNTIME=\"$version\" \"$@\"";
            var start = new ProcessStartInfo("sudo") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[]
            {
                "-n", "unshare", "-m", "--propagation", "private", "sh", "-c", script, "sh", source, target,
                Id("Uid"), Id("Gid"), Environment.GetEnvironmentVariable("HOME") ?? "/tmp",
                Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "", Path.GetTempPath(),
                Environment.Version.ToString()
            }.Concat(child).Concat(new[] { "mvcc", "split-shm-open", filename, "-", "same" })) start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            var lines = (await stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            output.WriteLine("namespace child exit " + process.ExitCode + ": " + string.Join(" / ", lines));
            if (process.ExitCode != 0 || lines.Length == 0) throw new Exception("namespace child failed: " + await stderr);
            lines.Last().Should().Be("done");
            return lines.First();
        }
    }
}
#endif
