// Fault lab: crash, full-disk, device-loss, sharing and alias scenarios against the public LiteDB API.
// faultlab run <scenario|all> [seconds-per-scenario] ; faultlab child ... is the crashed process.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace FaultLab
{
    internal static partial class Program
    {
        internal static readonly bool Win = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        internal static readonly bool Mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        internal static double Budget = 40;
        internal static string Root;

        private static readonly Dictionary<string, Action> Scenarios = new Dictionary<string, Action>
        {
            ["kill"] = Crash.Kill, ["killmix"] = Crash.KillMix, ["killrebuild"] = Crash.KillRebuild, ["second"] = Crash.SecondOpener,
            ["interrupt"] = Crash.Interrupt, ["interruptopen"] = Crash.InterruptOpen, ["compressed"] = Crash.Compressed, ["selftest"] = Crash.SelfTest,
            ["hold"] = Sharing.Hold, ["bytelock"] = Sharing.ByteLock, ["mapped"] = Sharing.Mapped, ["scanner"] = Sharing.Scanner, ["rebuildhold"] = Sharing.RebuildHold, ["scannerlog"] = Sharing.ScannerWrites,
            ["alias"] = Paths.Alias, ["longpath"] = Paths.LongPath, ["readonly"] = Paths.ReadOnly, ["special"] = Paths.Special,
            ["full"] = Volumes.Full, ["fullops"] = Volumes.FullOps, ["detach"] = Volumes.Detach, ["snapshot"] = Volumes.Snapshot, ["ntfskill"] = Volumes.KillNtfs, ["volkill"] = Volumes.Kill,
        };

        private static int Main(string[] a)
        {
            Thread.CurrentThread.CurrentCulture = Thread.CurrentThread.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
            if (a.Length > 0 && a[0] == "child") return Child.Run(a);
            if (a.Length > 0 && a[0] == "one")
            {
                Budget = double.Parse(a[2]);
                Root = Path.Combine(Path.GetTempPath(), "faultlab-" + a[1] + "-" + Process.GetCurrentProcess().Id);
                Directory.CreateDirectory(Root);
                Root = new DirectoryInfo(Root).FullName;
                try { Scenarios[a[1]](); Say(a[1], "done", "INFO", "scenario ended"); return 0; }
                catch (Exception e) { Say(a[1], "harness", "FAIL", "scenario threw " + e); return 1; }
                finally { Volumes.CleanUp(); }
            }
            var names = a.Length < 2 || a[1] == "all" ? Scenarios.Keys.ToArray() : a[1].Split(',');
            var budget = a.Length > 2 ? a[2] : "40";
            foreach (var name in names)
            {
                // Each scenario runs in its own process: a hang or a dead process is a result, not the end of the run.
                using var p = Start("one", name, budget);
                p.OutputDataReceived += (s, e) => { if (e.Data != null) Console.WriteLine(e.Data); };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) Console.WriteLine("  stderr: " + e.Data); };
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
                if (!p.WaitForExit((int)(double.Parse(budget) * 6000 + 600000))) { Say(name, "runner", "FAIL", "HANG: killed"); try { p.Kill(); } catch { } }
                else { p.WaitForExit(); if (p.ExitCode != 0) Say(name, "runner", "FAIL", "exit code " + p.ExitCode); }
            }
            return 0;
        }

        internal static void Say(string scenario, string variant, string verdict, string detail) =>
            Console.WriteLine("RESULT|" + scenario + "|" + variant + "|" + verdict + "|" + detail.Replace("\r", "").Replace("\n", " / "));

        internal static Process Start(params string[] args)
        {
            var self = Process.GetCurrentProcess().MainModule.FileName;
            var dll = typeof(Program).Assembly.Location;
            var info = Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? new ProcessStartInfo(self, "\"" + dll + "\" " + Quote(args)) : new ProcessStartInfo(self, Quote(args));
            info.UseShellExecute = false; info.RedirectStandardOutput = info.RedirectStandardError = true;
            return Process.Start(info);
        }

        private static string Quote(string[] args) => string.Join(" ", args.Select(x => "\"" + x + "\""));

        internal static string Tool(string file, string args, bool fail = true, string input = null)
        {
            var info = new ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input != null };
            using var p = Process.Start(info);
            if (input != null) { p.StandardInput.Write(input); p.StandardInput.Close(); }
            var err = p.StandardError.ReadToEndAsync();
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            if (fail && p.ExitCode != 0) throw new Exception(file + " " + args + " -> " + p.ExitCode + ": " + text + err.Result);
            return text;
        }

        internal static string Try(Action action)
        {
            try { action(); return "ok"; }
            catch (Exception e) { return Short(e); }
        }

        internal static string Short(Exception e)
        {
            var code = e is LiteDB.LiteException l ? "(" + l.ErrorCode + ")" : e is IOException ? "(0x" + e.HResult.ToString("X") + ")" : "";
            var m = e.Message.Split('\n')[0].Trim();
            return e.GetType().Name + code + ": " + (m.Length > 150 ? m.Substring(0, 150) : m) + (e.InnerException != null ? " <- " + e.InnerException.GetType().Name : "");
        }

        // Runs an action with a time limit; a blocked thread is abandoned and reported.
        internal static string Timed(int ms, Action action)
        {
            string r = null;
            var w = Stopwatch.StartNew();
            var t = new Thread(() => r = Try(action)) { IsBackground = true };
            t.Start();
            if (!t.Join(ms)) return "BLOCKED>" + ms / 1000 + "s";
            return r + (w.ElapsedMilliseconds > 3000 ? " [" + w.ElapsedMilliseconds / 1000 + "s]" : "");
        }

        internal static string Dir(string name) { var d = Path.Combine(Root, name); Directory.CreateDirectory(d); return d; }
        internal static string LogOf(string f) => Path.Combine(Path.GetDirectoryName(f), Path.GetFileNameWithoutExtension(f) + "-log" + Path.GetExtension(f));
        internal static string Ls(string dir) => string.Join(",", new DirectoryInfo(dir).GetFiles().OrderBy(x => x.Name).Select(x => x.Name + ":" + x.Length));
    }

    /// <summary>Counts outcomes, keeps the first few details of each.</summary>
    internal sealed class Tally
    {
        private readonly SortedDictionary<string, int> _n = new SortedDictionary<string, int>();
        internal void Add(string k) { lock (_n) { _n.TryGetValue(k, out var c); _n[k] = c + 1; } }
        public override string ToString() { lock (_n) return string.Join("; ", _n.Select(x => x.Value + "x " + x.Key)); }
    }
}
