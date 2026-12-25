#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>Unix only: descriptor counts (design 5.4 asks for Linux and macOS).</summary>
    public sealed class UnixOneFileFactAttribute : FactAttribute
    {
        public UnixOneFileFactAttribute()
        {
            Skip = OneFileTestPlatform.Reason ?? (OperatingSystem.IsWindows() ? "Descriptor counts are measured on Linux and macOS." : null);
        }
    }

    /// <summary>
    /// Shared linger slice S3a: what the ticker and the drain worker leave at process exit and
    /// assembly unload (P10, P14), and what the cap bounds (P8: descriptors and mappings).
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerTickerLifetime_Tests : SharedLingerDutyFixture
    {
        private readonly ITestOutputHelper _output;

        public SharedLingerTickerLifetime_Tests(ITestOutputHelper output) => _output = output;

        private static SharedMemoryReaderTable IdleTable(string filename)
        {
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(new ConnectionString
            { Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = Lingering }))
            {
                db.GetCollection("docs").Count();
                table = Engine(db).MappedReaderTable;
            }
            table.Idle.Should().BeTrue();
            return table;
        }

        // P10: exit while a drain runs on the worker and never finishes.
        [OneFileFact]
        public async Task Exit_waits_for_a_running_drain_at_most_its_bound()
        {
            using var child = new MvccProcess("one-file-linger-exit-stuck", Filename, null);
            (await child.ReadLine(TimeSpan.FromSeconds(20))).Should().Be("draining:" + SharedIdleTicker.WorkerName + " (unchanged)");
            child.Send("exit");
            await child.Expect("done");
            var clock = Stopwatch.StartNew();
            await child.Finish();
            clock.Stop();
            _output.WriteLine($"exit after a stuck drain: {clock.ElapsedMilliseconds} ms (bound {SharedParticipantRegistry.ExitWait.TotalMilliseconds} ms)");
            clock.Elapsed.Should().BeGreaterThan(SharedParticipantRegistry.ExitWait - TimeSpan.FromMilliseconds(500), "exit gives the drain its bound");
            clock.Elapsed.Should().BeLessThan(SharedParticipantRegistry.ExitWait + TimeSpan.FromMilliseconds(2500), "and no more");
            using var db = new LiteDatabase(Filename);
            Docs(db).Should().Equal("1=acknowledged");
        }

        // P14: unload with a release that fails still disposes the ticker and stops the worker,
        // and nothing of linger keeps the collectible load context alive.
        [OneFileFact]
        public void Unload_disposes_the_ticker_and_stops_the_worker_even_when_a_release_fails()
        {
            var context = this.UnloadWithIdleParticipant(out var state);
            state.Should().Be("idle:1 armed:True release-failed:True shutdown:True timer:False armed:False worker:False count:0 " +
                "after-unload: idle:0 armed:False");
            for (var attempt = 0; context.IsAlive && attempt < 50; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (context.IsAlive) Thread.Sleep(100);
            }
            context.IsAlive.Should().BeFalse("the load context is collected after unload");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private WeakReference UnloadWithIdleParticipant(out string state)
        {
            var context = new AssemblyLoadContext("linger-unload-" + Guid.NewGuid().ToString("N"), isCollectible: true);
            var assembly = context.LoadFromAssemblyPath(typeof(LiteDatabase).Assembly.Location);
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            object Get(string type, string member) => assembly.GetType(type, true).GetProperty(member, Flags).GetValue(null);
            const string Ticker = "LiteDB.Client.Shared.SharedIdleTicker";
            var database = assembly.GetType("LiteDB.LiteDatabase", true);
            var db = (IDisposable)database.GetConstructor(new[] { typeof(string), assembly.GetType("LiteDB.BsonMapper", true) })
                .Invoke(new object[] { $"filename={Filename};connection=shared;shared one file=true;shared linger={Lingering}", null });
            db.Dispose();
            var before = $"idle:{Get(Ticker, "Count")} armed:{Get(Ticker, "Armed")}";
            var failed = false;
            assembly.GetType("LiteDB.Client.Shared.SharedMemoryFinalClose", true).GetField("FinalCloseStage", Flags)
                .SetValue(null, new Action<string>(stage =>
                {
                    if (stage != "begin") return;
                    failed = true;
                    throw new InvalidOperationException("The release at unload fails.");
                }));
            context.Unload();
            state = $"{before} release-failed:{failed} shutdown:{Get(Ticker, "IsShutdown")} timer:{Get(Ticker, "HasTimer")} " +
                $"armed:{Get(Ticker, "Armed")} worker:{Get(Ticker, "WorkerRunning")} count:{Get(Ticker, "Count")}";
            // After shutdown nothing lingers: a connection disposed now closes at once and arms no timer.
            assembly.GetType("LiteDB.Client.Shared.SharedMemoryFinalClose", true).GetField("FinalCloseStage", Flags).SetValue(null, null);
            var late = (IDisposable)database.GetConstructor(new[] { typeof(string), assembly.GetType("LiteDB.BsonMapper", true) })
                .Invoke(new object[] { $"filename={Path.Combine(_directory, "late.db")};connection=shared;shared one file=true;shared linger={Lingering}", null });
            late.Dispose();
            state += $" after-unload: idle:{Get(Ticker, "Count")} armed:{Get(Ticker, "Armed")}";
            return new WeakReference(context);
        }

        // Review C1-8-3: a last release that comes after the unload's release scan visited its
        // participant must not leave it idle with nobody to release it.
        [OneFileFact]
        public void Unload_closes_a_participant_whose_last_release_comes_after_the_release_scan()
        {
            var weak = this.UnloadWhileReleasingLast(out var state);
            state.Should().Be("visited:True closed:True idle:0");
            using (var direct = new LiteDatabase(Filename)) direct.GetCollection("docs").Count().Should().Be(0);
            weak.Should().NotBeNull();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private WeakReference UnloadWhileReleasingLast(out string state)
        {
            var context = new AssemblyLoadContext("linger-unload-race-" + Guid.NewGuid().ToString("N"), isCollectible: true);
            var assembly = context.LoadFromAssemblyPath(typeof(LiteDatabase).Assembly.Location);
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var database = assembly.GetType("LiteDB.LiteDatabase", true);
            var db = (IDisposable)database.GetConstructor(new[] { typeof(string), assembly.GetType("LiteDB.BsonMapper", true) })
                .Invoke(new object[] { $"filename={Filename};connection=shared;shared one file=true;shared linger={Lingering}", null });
            // DatabaseEngine.Of, against the copy loaded in the context: unwrap the connection lease.
            var engine = assembly.GetType("LiteDB.Client.Shared.SharedConnectionLease", true).GetMethod("Unwrap", Flags)
                .Invoke(null, new[] { database.GetField("_engine", Instance).GetValue(db) });
            var table = engine.GetType().GetProperty("MappedReaderTable", Instance).GetValue(engine);
            var visited = false;
            assembly.GetType("LiteDB.Client.Shared.SharedParticipantRegistry", true).GetField("AttachStage", Flags)
                .SetValue(null, new Action<string>(stage =>
                {
                    if (stage != "exit-visited" || visited) return;
                    visited = true;
                    db.Dispose(); // the scan already passed this participant while it was in use
                }));
            context.Unload();
            var closed = table.GetType().GetProperty("Closed", Instance).GetValue(table);
            var idle = assembly.GetType("LiteDB.Client.Shared.SharedIdleTicker", true).GetProperty("Count", Flags).GetValue(null);
            state = $"visited:{visited} closed:{closed} idle:{idle}";
            return new WeakReference(context);
        }

        // P8: descriptors and mappings of idle participants stay bounded by the cap. The numbers
        // are printed so a hosted run on Linux and macOS can tell whether the cap of 8 is too high.
        // Database files (in the test directory) are asserted; the runtime's named-mutex backing
        // files (whose encoded names contain the directory) are reported, with a linger-off
        // comparison, because the runtime and not the participant decides when they close.
        [UnixOneFileFact]
        public void Idle_participants_hold_a_bounded_number_of_descriptors()
        {
            var name = Path.GetFileName(_directory);
            var baseline = Held(name);
            for (var i = 0; i < SharedIdleTicker.Cap; i++) IdleTable(Path.Combine(_directory, "db" + i + ".db"));
            var full = Settled(name);
            for (var i = SharedIdleTicker.Cap; i < 2 * SharedIdleTicker.Cap; i++)
            {
                IdleTable(Path.Combine(_directory, "db" + i + ".db"));
                // Each one evicts the oldest; while that drain runs the cap refuses the next idle
                // entry (I9), so the next one waits until the evicted participant is closed.
                SpinWait.SpinUntil(() => SharedIdleTicker.Draining == 0, TimeSpan.FromSeconds(10)).Should().BeTrue("the evicted participant drains on the worker");
            }
            SpinWait.SpinUntil(() => !SharedIdleTicker.WorkerRunning, TimeSpan.FromSeconds(10)).Should().BeTrue();
            var twice = Settled(name);
            SharedIdleTicker.Count.Should().Be(SharedIdleTicker.Cap);
            LiteDatabase.ReleaseAllIdle();
            var released = Held(name);
            for (var i = 0; i < SharedIdleTicker.Cap; i++)
                using (var db = new LiteDatabase(new ConnectionString { Filename = Path.Combine(_directory, "off" + i + ".db"), Connection = ConnectionType.Shared, SharedOneFile = true }))
                    db.GetCollection("docs").Count();
            var off = Held(name);
            Thread.Sleep(2500);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var settled = Held(name);
            static string Row((int Files, int FileMaps, int Mutexes, int MutexMaps, int Locks) h) => $"files {h.Files}, file maps {h.FileMaps}, mutex fds {h.Mutexes}, mutex maps {h.MutexMaps}";
            var report = $"{RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}, cap {SharedIdleTicker.Cap}, {DescriptorLimit()}\n" +
                $"  baseline: {Row(baseline)}\n  {SharedIdleTicker.Cap} idle: {Row(full)}\n  {2 * SharedIdleTicker.Cap} opened, {SharedIdleTicker.Cap} idle: {Row(twice)}\n" +
                $"  all released: {Row(released)}\n  +{SharedIdleTicker.Cap} opened and closed with linger off: {Row(off)}\n  2.5 s and a GC later: {Row(settled)}\n" +
                $"  per idle participant: files {(full.Files - baseline.Files) / (double)SharedIdleTicker.Cap:0.##}, " +
                $"mutex fds {(full.Mutexes - baseline.Mutexes) / (double)SharedIdleTicker.Cap:0.##}";
            _output.WriteLine(report);
            Console.WriteLine("linger-descriptors: " + report);
            full.Files.Should().BeGreaterThan(baseline.Files, "the count sees the idle participants' descriptors");
            twice.Files.Should().Be(full.Files, "from the ninth on, each idle entry closes the oldest");
            twice.FileMaps.Should().Be(full.FileMaps);
            released.Files.Should().Be(baseline.Files);
            released.FileMaps.Should().Be(baseline.FileMaps);
        }

        /// <summary>
        /// What is held once no <c>-lock</c> file is open: the holder thread gives the mutex and the lock
        /// back shortly after the call that had them, also after Dispose (SharedMutexOwner.Exit).
        /// </summary>
        private static (int Files, int FileMaps, int Mutexes, int MutexMaps, int Locks) Settled(string name)
        {
            var held = Held(name);
            SpinWait.SpinUntil(() => held.Locks == 0 || (held = Held(name)).Locks == 0, TimeSpan.FromSeconds(10)).Should().BeTrue("no idle participant keeps a lock file");
            return held;
        }

        /// <summary>
        /// Open descriptors and mappings of this process: files inside the directory called
        /// <paramref name="name"/>, and other paths that contain the name (named-mutex backing files).
        /// </summary>
        private static (int Files, int FileMaps, int Mutexes, int MutexMaps, int Locks) Held(string name)
        {
            var inside = "/" + name + "/";
            var descriptors = new List<string>();
            var mappings = new HashSet<string>();
            if (OperatingSystem.IsLinux())
            {
                foreach (var fd in Directory.GetFiles("/proc/self/fd"))
                {
                    string target = null;
                    try { target = new FileInfo(fd).LinkTarget; }
                    catch (IOException) { /* Closed while enumerating. */ }
                    if (target != null && target.Contains(name, StringComparison.Ordinal)) descriptors.Add(target);
                }
                foreach (var line in File.ReadAllLines("/proc/self/maps"))
                    if (line.Contains(name, StringComparison.Ordinal)) mappings.Add(line.Substring(line.IndexOf('/')));
            }
            else
            {
                // macOS: lsof lists descriptors (numeric fd) and mapped files (txt/mem) with their paths.
                var lsof = Process.Start(new ProcessStartInfo("lsof", $"-n -P -p {Environment.ProcessId} -F fn")
                { RedirectStandardOutput = true, UseShellExecute = false });
                var output = lsof.StandardOutput.ReadToEnd();
                lsof.WaitForExit();
                string field = null;
                foreach (var line in output.Split('\n'))
                {
                    if (line.StartsWith("f", StringComparison.Ordinal)) field = line.Substring(1);
                    else if (line.StartsWith("n", StringComparison.Ordinal) && line.Contains(name, StringComparison.Ordinal))
                    {
                        if (field != null && field.All(char.IsDigit)) descriptors.Add(line.Substring(1));
                        else mappings.Add(line.Substring(1));
                    }
                }
            }
            return (descriptors.Count(path => path.Contains(inside, StringComparison.Ordinal)),
                mappings.Count(path => path.Contains(inside, StringComparison.Ordinal)),
                descriptors.Count(path => !path.Contains(inside, StringComparison.Ordinal)),
                mappings.Count(path => !path.Contains(inside, StringComparison.Ordinal)),
                descriptors.Count(path => path.EndsWith("-lock", StringComparison.Ordinal)));
        }

        private static string DescriptorLimit()
        {
            try
            {
                if (OperatingSystem.IsLinux())
                    return File.ReadAllLines("/proc/self/limits").FirstOrDefault(line => line.StartsWith("Max open files", StringComparison.Ordinal)) ?? "unknown";
                var shell = Process.Start(new ProcessStartInfo("/bin/sh", "-c \"ulimit -n\"") { RedirectStandardOutput = true, UseShellExecute = false });
                var value = shell.StandardOutput.ReadToEnd().Trim();
                shell.WaitForExit();
                return "ulimit -n " + value;
            }
            catch (Exception error) { return "unknown (" + error.GetType().Name + ")"; }
        }
    }
}
#endif
