using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using LiteDB;
using static FaultLab.Program;

namespace FaultLab
{
    internal static class Paths
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetShortPathNameW(string l, StringBuilder s, uint n);

        private static IEnumerable<(string name, Func<string, string> make)> Aliases()
        {
            if (Win || Mac) yield return ("case", f => Path.Combine(Path.GetDirectoryName(f), Path.GetFileName(f).ToUpperInvariant()));
            if (Win || Mac) yield return ("dircase", f => Path.Combine(Path.GetDirectoryName(f).ToUpperInvariant(), Path.GetFileName(f)));
            yield return ("symlinkdir", f => { var l = Path.GetDirectoryName(f) + "-lnk"; if (Win) Tool("cmd.exe", "/c mklink /D \"" + l + "\" \"" + Path.GetDirectoryName(f) + "\""); else Tool("ln", "-s \"" + Path.GetDirectoryName(f) + "\" \"" + l + "\""); return Path.Combine(l, Path.GetFileName(f)); });
            yield return ("symlinkfile", f => { var l = Path.Combine(Path.GetDirectoryName(f), "lnk.db"); if (Win) Tool("cmd.exe", "/c mklink \"" + l + "\" \"" + f + "\""); else Tool("ln", "-s \"" + f + "\" \"" + l + "\""); return l; });
            yield return ("hardlink", f => { var l = Path.Combine(Path.GetDirectoryName(f), "hard.db"); if (Win) Tool("cmd.exe", "/c mklink /H \"" + l + "\" \"" + f + "\""); else Tool("ln", "\"" + f + "\" \"" + l + "\""); return l; });
            if (Win)
            {
                yield return ("junction", f => { var l = Path.GetDirectoryName(f) + "-jct"; Tool("cmd.exe", "/c mklink /J \"" + l + "\" \"" + Path.GetDirectoryName(f) + "\""); return Path.Combine(l, Path.GetFileName(f)); });
                yield return ("subst", f => { Tool("subst.exe", "Q: \"" + Path.GetDirectoryName(f) + "\""); return "Q:\\" + Path.GetFileName(f); });
                yield return ("extended", f => @"\\?\" + f);
                yield return ("device", f => @"\\.\" + f);
                yield return ("short83", f => { var s = new StringBuilder(400); GetShortPathNameW(f, s, 400); if (s.ToString() == f) throw new Exception("no 8.3 name on this volume"); return s.ToString(); });
                yield return ("trailingdot", f => f + ".");
                yield return ("trailingspace", f => f + " ");
                yield return ("stream", f => f + "::$DATA");
                yield return ("unc", f => @"\\localhost\" + f[0] + "$" + f.Substring(2));
            }
            if (Mac) yield return ("nfd", f => Path.Combine(Path.GetDirectoryName(f), Path.GetFileName(f).Normalize(NormalizationForm.FormD)));
        }

        internal static void Alias()
        {
            foreach (var (name, make) in Aliases())
            {
                var file = Path.Combine(Dir("Long Folder Name " + name), "Größe database.db"); var log = new List<string>();
                var v = "ok"; var acked = 0; var tried = 0;
                try
                {
                    using (var w = new Writer("mix", file, 1, 3, 0)) { w.Ready(30000); var t = Stopwatch.StartNew(); while (w.Acked < 30 && t.ElapsedMilliseconds < 20000) System.Threading.Thread.Sleep(5); w.Kill(); w.Drain(20000); acked = w.Acked; tried = w.Tried; }
                    var alias = make(file);
                    var a = Work.Verify(alias, acked, tried, out var c); log.Add("crashed file through alias: " + (a ?? "ok") + " logs " + Directory.GetFiles(Path.GetDirectoryName(file), "*-log*").Length);
                    if (a != null && !a.StartsWith("OPEN")) v = "BAD";
                    a = Work.Verify(file, acked, tried, out c); log.Add("then directly: " + (a ?? "ok"));
                    if (a != null) { v = "BAD"; }
                    acked = tried = c;
                    using (var one = new LiteDatabase(file))
                    {
                        Work.Batch(one, ++acked);
                        LiteDatabase two = null; var o = Try(() => two = new LiteDatabase(alias)); log.Add("second open in process: " + o);
                        if (two != null) { log.Add("write: " + Try(() => { Work.Batch(two, acked + 1); acked++; Work.Batch(one, acked + 1); acked++; })); log.Add("sees: " + (Work.Check(two, acked, acked, out _) ?? "ok")); two.Dispose(); }
                        tried = acked;
                        using var p = Start("child", "open", alias, "0", "0"); log.Add("other process: " + p.StandardOutput.ReadToEnd().Trim()); p.WaitForExit();
                        if (p.ExitCode == 0) v = "BAD";
                        Work.Batch(one, ++acked); tried = acked;
                    }
                    a = Work.Verify(file, acked, tried, out c); if (a != null) { v = "BAD"; log.Add("end: " + a); }
                    log.Add(Ls(Path.GetDirectoryName(file)));
                }
                catch (Exception e) { log.Add(Short(e)); v = acked == 0 || log.Count == 1 ? "SKIP" : "BAD"; }
                finally { if (Win && name == "subst") Tool("subst.exe", "Q: /D", false); }
                Say("alias", name, v == "ok" ? "PASS" : v == "SKIP" ? "SKIP" : "FAIL", string.Join(" | ", log));
            }
        }

        internal static void LongPath()
        {
            // Length of the whole path, then of the file name alone.
            foreach (var total in new[] { 240, 247, 250, 254, 255, 256, 258, 259, 260, 263, 264, 300 }) One("path" + total, total, 0);
            foreach (var name in new[] { 240, 246, 247, 250, 251, 252, 255 }) One("name" + name, 0, name);
        }

        private static void One(string variant, int total, int name)
        {
            var log = new List<string>(); string file;
            try
            {
                var dir = Dir("p");
                if (name > 0) file = Path.Combine(dir, new string('n', name - 3) + ".db");
                else
                {
                    while (dir.Length < total - 60) { dir = Path.Combine(dir, new string('d', Math.Min(40, total - 20 - dir.Length))); }
                    Directory.CreateDirectory(dir); file = Path.Combine(dir, new string('f', total - dir.Length - 4) + ".db");
                }
            }
            catch (Exception e) { Say("longpath", variant, "SKIP", Short(e)); return; }
            LiteDatabase db = null; var acked = 0; var tried = 0;
            var o = Try(() => { db = new LiteDatabase(file); }); log.Add("open=" + o);
            if (db != null)
            {
                log.Add("write=" + Try(() => { Work.Setup(db); for (var i = 0; i < 3; i++) { tried = acked + 1; Work.Batch(db, acked + 1); acked++; } }));
                log.Add("checkpoint=" + Try(() => db.Checkpoint())); log.Add("rebuild=" + Try(() => db.Rebuild())); log.Add("write2=" + Try(() => { tried = acked + 1; Work.Batch(db, acked + 1); acked++; }));
                log.Add("sort=" + Try(() => db.GetCollection("a").Query().OrderBy("p").ToList()));
                log.Add("dispose=" + Try(() => db.Dispose()));
            }
            var v = acked == 0 ? null : Work.Verify(file, acked, tried, out _);
            Say("longpath", variant, v == null ? "PASS" : "FAIL", "len " + file.Length + " " + string.Join(" ", log) + " | " + (v ?? "ok") + " | files " + Directory.GetFiles(Path.GetDirectoryName(file)).Length);
        }

        internal static void ReadOnly()
        {
            foreach (var what in new[] { "data", "log", "both", "directory" })
                foreach (var crashed in new[] { false, true })
                {
                    if (!crashed && (what == "log" || what == "both")) continue;
                    var file = Path.Combine(Dir("ro-" + what + crashed), "t.db"); var dir = Path.GetDirectoryName(file); int acked, tried;
                    using (var w = new Writer("single", file, 1, 3, 0)) { w.Ready(30000); while (w.Acked < 12 && w.Error == null) System.Threading.Thread.Sleep(5); w.Kill(); w.Drain(20000); acked = w.Acked; tried = w.Tried; }
                    if (!crashed) { Work.Verify(file, acked, tried, out var c); acked = tried = c; }
                    var before = Hash(file) + Hash(LogOf(file));
                    if (what == "data" || what == "both") File.SetAttributes(file, FileAttributes.ReadOnly);
                    if (what == "log" || what == "both") File.SetAttributes(LogOf(file), FileAttributes.ReadOnly);
                    if (what == "directory") { if (Win) Tool("icacls.exe", "\"" + dir + "\" /deny *S-1-1-0:(WD,AD,DC)"); else Tool("chmod", "555 \"" + dir + "\""); }
                    var log = new List<string>();
                    var ro = Work.Verify(file, acked, tried, out _, readOnly: true); log.Add("read-only open: " + (ro ?? "ok"));
                    log.Add("changed: " + (Hash(file) + Hash(LogOf(file)) != before));
                    LiteDatabase db = null; log.Add("writable open: " + Try(() => db = new LiteDatabase(file)));
                    if (db != null) { log.Add("batch: " + Try(() => { tried = Math.Max(tried, acked + 1); if (Work.Check(db, acked, tried, out var c) != null) throw new Exception("bad state"); tried = Math.Max(tried, c + 1); Work.Batch(db, c + 1); acked = c + 1; })); log.Add("checkpoint: " + Try(() => db.Checkpoint())); log.Add("dispose: " + Try(() => db.Dispose())); }
                    if (what == "directory") { if (Win) Tool("icacls.exe", "\"" + dir + "\" /remove:d *S-1-1-0"); else Tool("chmod", "755 \"" + dir + "\""); }
                    foreach (var f in Directory.GetFiles(dir)) File.SetAttributes(f, FileAttributes.Normal);
                    var v = Work.Verify(file, acked, tried, out _);
                    Say("readonly", what + (crashed ? "/crashed" : "/closed"), v == null && (ro == null || ro.StartsWith("OPEN")) ? "PASS" : "FAIL", string.Join(" | ", log) + " | after: " + (v ?? "ok") + " | " + Ls(dir));
                }
        }

        private static string Hash(string f)
        {
            if (!File.Exists(f)) return "-";
            using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var h = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(h.ComputeHash(s));
        }

        internal static void Special()
        {
            foreach (var n in new[] { "noext", "a b;c.db", "it's %TEMP% #1.db", "\U0001F600.db", "u\u0308.db", ".hidden", "a.b.c.db", "x-log.db", "con.db", "nul", "t.db:stream", "end.", "end " })
            {
                var file = Dir("sp" + n.GetHashCode()) + Path.DirectorySeparatorChar + n; var acked = 0;
                var r = Try(() => { using var db = new LiteDatabase(new ConnectionString { Filename = file }); Work.Setup(db); Work.Batch(db, 1); acked = 1; db.Rebuild(); Work.Batch(db, 2); acked = 2; });
                var v = acked == 0 ? null : Work.Verify(file, acked, acked, out _);
                Say("special", n, v == null ? "PASS" : "FAIL", r + " | acked " + acked + " " + (v ?? "ok") + " | " + Ls(Path.GetDirectoryName(file)));
            }
        }
    }
}
