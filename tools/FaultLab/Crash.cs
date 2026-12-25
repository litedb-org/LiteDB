using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB;
using static FaultLab.Program;

namespace FaultLab
{
    internal static class Crash
    {
        internal static void Kill() { Rounds("kill", "single", Dir("k"), ""); }
        internal static void KillMix() { Rounds("killmix", "mix", Dir("k"), ""); }
        internal static void KillRebuild() { Rounds("killrebuild", "rebuild", Dir("k"), ""); }

        /// <summary>The oracle must notice a lost log, a stale data file and one changed payload.</summary>
        internal static void SelfTest()
        {
            var file = Path.Combine(Dir("x"), "t.db"); int acked, tried;
            using (var w = new Writer("single", file, 1, 3, 0)) { w.Ready(30000); while (w.Acked < 30 && w.Error == null) Thread.Sleep(2); w.Kill(); w.Drain(20000); acked = w.Acked; tried = w.Tried; }
            var copy = Path.Combine(Dir("y"), "t.db"); File.Copy(file, copy); File.Copy(LogOf(file), LogOf(copy));
            var good = Work.Verify(file, acked, tried, out var c);
            File.Delete(LogOf(copy)); var lost = Work.Verify(copy, acked, tried, out _);
            using (var db = new LiteDatabase(file)) db.GetCollection("a").Update(new BsonDocument { ["_id"] = c * 10 + 1, ["k"] = "b" + c, ["p"] = "?" });
            var wrong = Work.Verify(file, acked, tried, out _); var stale = Work.Verify(file, c + 1, c + 1, out _);
            Say("selftest", "oracle", good == null && lost != null && wrong != null && stale != null ? "PASS" : "FAIL", "good=" + (good ?? "ok") + " | no log=" + lost + " | changed=" + wrong + " | stale=" + stale);
        }

        internal static void Compressed()
        {
            if (!Win) { Say("compressed", "-", "SKIP", "Windows only"); return; }
            var d = Dir("compressed");
            Tool("compact.exe", "/c \"" + d + "\"");
            Rounds("compressed", "mix", d, "");
        }

        /// <summary>Kill the writer at random moments and check the file each time, on the same database throughout.</summary>
        internal static void Rounds(string name, string mode, string dir, string cs, double share = 1)
        {
            var file = Path.Combine(dir, "t.db");
            var rnd = new Random(42); var acked = 0; var next = 1; var tally = new Tally(); var rounds = 0; var bad = 0; var slow = 0L;
            var end = DateTime.UtcNow.AddSeconds(Budget * share);
            while (DateTime.UtcNow < end)
            {
                rounds++;
                using (var w = new Writer(mode, file, next, rnd.Next(), acked, cs))
                {
                    var ready = w.Ready(30000);
                    if (!ready && w.Error != null) { tally.Add("child: " + w.Error); if (++bad > 3) break; }
                    Thread.Sleep(rnd.Next(rnd.Next(3) == 0 ? 20 : 400));
                    w.Kill();
                    // Half of the time open while the operating system may still be ending the process.
                    var immediate = rnd.Next(2) == 0;
                    if (!immediate) w.P.WaitForExit();
                    var t = Stopwatch.StartNew();
                    string early = null;
                    if (immediate)
                    {
                        early = Work.Verify(file, w.Acked, int.MaxValue, out _);
                        if (early != null) tally.Add("opened during process end: " + (early.StartsWith("OPEN") ? early : "BAD " + early));
                    }
                    slow = Math.Max(slow, t.ElapsedMilliseconds);
                    if (!w.Drain(20000)) tally.Add("child output did not end");
                    if (w.Error != null && ready) tally.Add("child: " + w.Error);
                    if (w.Op != "") tally.Add("killed in " + w.Op);
                    var r = Work.Verify(file, w.Acked, w.Tried, out var c);
                    if (r != null && r.Contains("Rebuild recovery is incomplete"))
                    {
                        tally.Add("marker blocks open after kill in " + w.Op);
                        r = Restore(file) ?? Work.Verify(file, w.Acked, w.Tried, out c);
                    }
                    if (r != null) { Say(name, "round" + rounds, "FAIL", r + " | acked " + w.Acked + " tried " + w.Tried + " op " + w.Op + " | " + Ls(dir)); if (++bad > 3) break; if (c == 0) break; }
                    acked = c; next = c + 1;
                }
                foreach (var old in Directory.GetFiles(dir, "*-backup*")) File.Delete(old);
                if (mode == "rebuild") foreach (var old in Directory.GetFiles(dir, "*-temp*")) { tally.Add("temp file left by a kill"); File.Delete(old); }
            }
            Say(name, mode, bad == 0 ? "PASS" : "FAIL", rounds + " kills, " + acked + " batches acknowledged, slowest open right after the kill " + slow + " ms; " + tally);
        }

        // What the error message tells a person to do.
        internal static string Restore(string file)
        {
            try
            {
                var dir = Path.GetDirectoryName(file); var b = Path.Combine(dir, "t-backup.db"); var bl = Path.Combine(dir, "t-log-backup.db");
                if (File.Exists(b)) { if (File.Exists(file)) File.Delete(file); File.Move(b, file); }
                if (File.Exists(bl)) { if (File.Exists(LogOf(file))) File.Delete(LogOf(file)); File.Move(bl, LogOf(file)); }
                File.Delete(Path.Combine(dir, "t-rebuild.db"));
                return null;
            }
            catch (Exception e) { return "manual restore: " + Short(e); }
        }

        internal static void SecondOpener()
        {
            var file = Path.Combine(Dir("s"), "t.db"); var tally = new Tally(); var acked = 0; var bad = 0;
            using (var w = new Writer("mix", file, 1, 7, 0))
            {
                w.Ready(30000);
                var end = DateTime.UtcNow.AddSeconds(Budget / 4);
                while (DateTime.UtcNow < end)
                    foreach (var ro in new[] { false, true })
                    {
                        var r = Try(() => { using var db = new LiteDatabase(new ConnectionString { Filename = file, ReadOnly = ro }); db.GetCollection("m").Count(); });
                        tally.Add((ro ? "read-only: " : "writable: ") + r); if (r == "ok") bad++;
                        // Copying is what backup tools do with a live file.
                        tally.Add("copy data: " + Cut(Try(() => File.Copy(file, file + ".copy", true)))); tally.Add("copy log: " + Cut(Try(() => { if (File.Exists(LogOf(file))) File.Copy(LogOf(file), file + ".copylog", true); })));
                    }
                if (w.Error != null) { tally.Add("writer disturbed: " + w.Error); bad++; }
                w.Kill(); w.Drain(20000); acked = w.Acked;
                var v = Work.Verify(file, w.Acked, w.Tried, out _); if (v != null) { bad++; tally.Add(v); }
            }
            Say("second", "opens-and-copies", bad == 0 ? "PASS" : "FAIL", acked + " batches; " + tally);
        }
        private static string Cut(string s) => s.Length > 60 ? s.Substring(0, 60) : s;

        /// <summary>Interrupts only while a database opens and closes; shows where anything but an interruption comes from.</summary>
        internal static void InterruptOpen()
        {
            var file = Path.Combine(Dir("io"), "t.db"); var tally = new Tally(); var bad = 0; var n = 0; var stuck = false;
            using (var db = new LiteDatabase(file)) { Work.Setup(db); for (var k = 1; k <= 5; k++) Work.Batch(db, k); }
            var stop = false;
            var t = new Thread(() =>
            {
                while (!Volatile.Read(ref stop))
                    try { n++; using var db = new LiteDatabase(file); if (Work.Check(db, 5, 5, out _) is string x) { tally.Add("BAD " + x); bad++; } else tally.Add("ok"); }
                    catch (ThreadInterruptedException) { tally.Add("interrupted"); }
                    catch (Exception e) { bad++; tally.Add(Short(e) + " AT " + string.Join(" < ", (e.StackTrace ?? "").Split('\n').Take(5).Select(z => z.Trim().Replace("LiteDB.", "")))); }
            }) { IsBackground = true };
            t.Start(); var rnd = new Random(1); var end = DateTime.UtcNow.AddSeconds(Budget);
            while (DateTime.UtcNow < end) { Thread.Sleep(rnd.Next(1, 12)); t.Interrupt(); }
            Volatile.Write(ref stop, true); if (!t.Join(60000)) stuck = true;
            var v = Work.Verify(file, 5, 5, out _);
            Say("interruptopen", "open", bad == 0 && !stuck && v == null ? "PASS" : "FAIL", n + " opens, stuck " + stuck + ", after " + (v ?? "ok") + "; " + tally);
        }

        internal static void Interrupt()
        {
            var file = Path.Combine(Dir("i"), "t.db"); var tally = new Tally(); var bad = 0; var acked = 0; var next = 1; var opens = 0; var rnd = new Random(5);
            var end = DateTime.UtcNow.AddSeconds(Budget / 2);
            while (DateTime.UtcNow < end)
            {
                opens++;
                var tried = next; var stop = false; string error = null;
                var t = new Thread(() =>
                {
                    LiteDatabase db = null;
                    while (db == null && !stop) try { db = new LiteDatabase(file); } catch (Exception e) { tally.Add("open: " + Short(e) + (e is ThreadInterruptedException ? "" : " AT " + string.Join(" < ", (e.StackTrace ?? "").Split('\n').Take(8).Select(z => z.Trim())))); }
                    try { Work.Setup(db); db.CheckpointSize = 40; } catch (Exception e) { tally.Add("setup: " + Short(e)); }
                    while (!stop)
                    {
                        try { tried = next; Work.Batch(db, next); acked = next++; }
                        catch (Exception e)
                        {
                            tally.Add("batch: " + Short(e));
                            string r = "x";
                            for (var z = 0; z < 50 && r != null; z++) { try { r = Work.Check(db, acked, tried, out var c); if (r == null) { acked = c; next = c + 1; } } catch (Exception x) { r = Short(x); } }
                            if (r != null) { error = r; break; }
                        }
                    }
                    for (var z = 0; z < 5; z++) try { db.Dispose(); break; } catch (Exception e) { tally.Add("dispose: " + Short(e)); }
                }) { IsBackground = true };
                t.Start();
                for (var z = 0; z < 60; z++) { Thread.Sleep(rnd.Next(1, 25)); t.Interrupt(); }
                stop = true;
                if (!t.Join(30000)) { Say("interrupt", "join", "FAIL", "HANG after interrupts"); return; }
                if (error != null) tally.Add("engine unusable: " + error);
                var v = Work.Verify(file, acked, tried, out var cc);
                if (v != null) { bad++; Say("interrupt", "open" + opens, "FAIL", v + " acked " + acked + " tried " + tried); break; }
                acked = cc; next = cc + 1;
            }
            Say("interrupt", "writer-thread", bad == 0 ? "PASS" : "FAIL", opens + " opens, " + acked + " batches; " + tally);
        }
    }
}
