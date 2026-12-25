using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Threading;
using LiteDB;
using static FaultLab.Program;

namespace FaultLab
{
    internal static class Sharing
    {
        private static int _n;
        // One database with batches 1..k in the data file and a few in the log.
        private static LiteDatabase Fresh(out string file, out int k)
        {
            file = Path.Combine(Dir("h" + ++_n), "t.db");
            var db = new LiteDatabase(file); Work.Setup(db); db.CheckpointSize = 0;
            for (k = 1; k <= 10; k++) Work.Batch(db, k);
            db.Checkpoint();
            for (; k <= 14; k++) Work.Batch(db, k);
            k = 14; return db;
        }

        /// <summary>Steps with something holding the file; then the holder goes away and the data must be there.</summary>
        private static void Steps(string scenario, string variant, Func<string, IDisposable> hold, string moment)
        {
            var db = Fresh(out var file, out var k); var acked = k; var tried = k; var log = new List<string>(); var stuck = false;
            void Step(string name, Action a) { if (stuck) return; var r = Timed(90000, a); log.Add(name + "=" + r); if (r.StartsWith("BLOCKED")) stuck = true; }
            void Write() { for (var i = 0; i < 3; i++) { tried = Math.Max(tried, acked + 1); Work.Batch(db, acked + 1); acked++; } }
            if (moment == "closed") Step("dispose", db.Dispose);
            IDisposable holder = null;
            var h = Try(() => holder = hold(file)); log.Add("hold=" + h);
            if (moment == "closed") Step("open", () => { db = null; db = new LiteDatabase(file); });
            if (db != null && moment != "closed" || moment == "closed" && log.Last() == "open=ok")
            {
                if (moment == "rebuild") Step("rebuild", () => db.Rebuild());
                if (moment != "close") { Step("write", Write); Step("checkpoint", () => db.Checkpoint()); Step("write2", Write); }
                Step("dispose", () => db.Dispose());
                Step("reopen-held", () => { db = null; db = new LiteDatabase(file); });
                if (db != null) Step("dispose2", () => db.Dispose());
            }
            holder?.Dispose();
            if (stuck) { Say(scenario, variant, "FAIL", string.Join(" ", log)); return; }
            var v = Work.Verify(file, acked, tried, out var c);
            var after = v ?? Try(() => { using var d = new LiteDatabase(file); Work.Batch(d, c + 1); d.Checkpoint(); });
            Say(scenario, variant, v == null && after == "ok" ? "PASS" : "FAIL", string.Join(" ", log) + " | released: " + after + " | " + Ls(Path.GetDirectoryName(file)));
        }

        internal static void Hold()
        {
            foreach (var target in new[] { "data", "log" })
                foreach (var moment in new[] { "open", "close", "closed", "rebuild" })
                    foreach (var share in new[] { FileShare.None, FileShare.Read, FileShare.ReadWrite, FileShare.ReadWrite | FileShare.Delete })
                    {
                        if (target == "log" && moment == "closed") continue; // no log after a clean close
                        Steps("hold", target + "/" + moment + "/" + share.ToString().Replace(", ", "+"),
                            f => new FileStream(target == "data" ? f : LogOf(f), FileMode.Open, FileAccess.Read, share), moment);
                    }
        }

        internal static void ByteLock()
        {
            foreach (var target in new[] { "data", "log" })
                foreach (var moment in new[] { "open", "close", "closed", "rebuild" })
                    foreach (var range in new[] { 8192L, long.MaxValue - 65536 })
                    {
                        if (target == "log" && moment == "closed") continue;
                        Steps("bytelock", target + "/" + moment + "/" + (range == 8192 ? "page0" : "whole"), f =>
                        {
                            var s = new FileStream(target == "data" ? f : LogOf(f), FileMode.Open, Win ? FileAccess.Read : FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                            try
                            {
#pragma warning disable CA1416
                                s.Lock(0, range);
#pragma warning restore CA1416
                            }
                            catch { s.Dispose(); throw; }
                            return s;
                        }, moment);
                    }
        }

        private sealed class Map : IDisposable
        {
            private readonly FileStream _s; private readonly MemoryMappedFile _m; private readonly MemoryMappedViewAccessor _v;
            internal Map(string f)
            {
                _s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                _m = MemoryMappedFile.CreateFromFile(_s, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
                _v = _m.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            }
            public void Dispose() { _v.Dispose(); _m.Dispose(); _s.Dispose(); }
        }

        /// <summary>A virus scanner maps a file to read it: on Windows the file can then not be shortened or deleted.</summary>
        internal static void Mapped()
        {
            foreach (var target in new[] { "data", "log" })
                foreach (var moment in new[] { "open", "close", "closed", "rebuild" })
                    if (target == "data" || moment != "closed")
                        Steps("mapped", target + "/" + moment, f => new Map(target == "data" ? f : LogOf(f)), moment);
        }

        /// <summary>Opens every file that appears or changes, holds it for a moment, as scanners and sync clients do.</summary>
        private sealed class Follow : IDisposable
        {
            private readonly Thread[] _t; private volatile bool _stop; internal int Opens;
            internal Follow(string dir, FileShare share, int hold, Func<string, bool> pick)
            {
                _t = Enumerable.Range(0, 3).Select(z => new Thread(() =>
                {
                    var r = new Random(z); var seen = new Dictionary<string, DateTime>();
                    while (!_stop)
                    {
                        string[] files; try { files = Directory.GetFiles(dir); } catch { continue; }
                        foreach (var f in files.Where(pick))
                        {
                            try
                            {
                                var w = File.GetLastWriteTimeUtc(f) ; if (seen.TryGetValue(f, out var s) && s == w && r.Next(20) != 0) continue; seen[f] = w;
                                using var x = new FileStream(f, FileMode.Open, FileAccess.Read, share); Interlocked.Increment(ref Opens); Thread.Sleep(r.Next(hold));
                            }
                            catch (Exception) { }
                        }
                        Thread.Sleep(1);
                    }
                }) { IsBackground = true }).ToArray();
                foreach (var t in _t) t.Start();
            }
            public void Dispose() { _stop = true; foreach (var t in _t) t.Join(); }
        }

        /// <summary>Exactly these files are opened once each during the installation of a rebuild and kept open for 8 seconds.</summary>
        internal static void RebuildHold()
        {
            foreach (var share in new[] { FileShare.ReadWrite, FileShare.ReadWrite | FileShare.Delete })
                foreach (var names in new[] { "t-temp.db", "t-backup.db", "t-rebuild.db", "t-log.db" }.Concat(Enumerable.Repeat("t-temp.db+t-backup.db", 8))))
                {
                    var db = Fresh(out var file, out var k); var dir = Path.GetDirectoryName(file); var got = new List<string>(); var stop = false; var log = new List<string>();
                    var threads = names.Split('+').Select(name => new Thread(() =>
                    {
                        // The replacement counts from the moment the installation starts.
                        while (name == "t-temp.db" && !stop && !File.Exists(Path.Combine(dir, "t-rebuild.db"))) { }
                        while (!stop)
                            try { using var s = new FileStream(Path.Combine(dir, name), FileMode.Open, FileAccess.Read, share); lock (got) got.Add(name); for (var i = 0; i < 80 && !stop; i++) Thread.Sleep(100); return; }
                            catch (Exception) { }
                    }) { IsBackground = true }).ToArray();
                    foreach (var t in threads) t.Start();
                    if (names == "t-log.db") while (got.Count == 0) Thread.Sleep(1);
                    log.Add("rebuild=" + Timed(60000, () => { try { db.Rebuild(); } catch (Exception e) { log.Add("state=" + e.Data["LiteDB.Rebuild.LiveState"] + " rollback errors=" + ((e.Data["LiteDB.Rebuild.RollbackErrors"] as AggregateException)?.InnerExceptions.Count ?? 0)); throw; } }));
                    log.Add("same connection=" + Try(() => db.GetCollection("m").Count())); Try(() => db.Dispose());
                    stop = true; foreach (var t in threads) t.Join();
                    log.Add("held " + string.Join("+", got)); log.Add("files " + Ls(dir));
                    var v = Work.Verify(file, k, k, out _); log.Add("reopen after release=" + (v ?? "ok"));
                    if (v != null) log.Add("after restoring by hand=" + (Crash.Restore(file) ?? Work.Verify(file, k, k, out _) ?? "ok"));
                    Say("rebuildhold", names + "/" + share.ToString().Replace(", ", "+"), v == null ? "PASS" : "FAIL", string.Join(" | ", log));
                }
        }

        internal static void Scanner()
        {
            foreach (var share in new[] { FileShare.ReadWrite | FileShare.Delete, FileShare.ReadWrite, FileShare.Read })
            {
                var file = Path.Combine(Dir("scan" + (int)share), "t.db"); var dir = Path.GetDirectoryName(file); var tally = new Tally(); var bad = 0; var acked = 0; var tried = 0; var n = 0; int opens;
                using (var s = new Follow(dir, share, 40, f => !Path.GetFileName(f).Contains("litedb-")))
                {
                    var end = DateTime.UtcNow.AddSeconds(Budget / 2);
                    while (DateTime.UtcNow < end && bad < 6)
                    {
                        n++; LiteDatabase db = null;
                        var o = Timed(60000, () => { db = new LiteDatabase(file); Work.Setup(db); });
                        if (o != "ok") { tally.Add("open " + o); try { db?.Dispose(); } catch { } if (o.Contains("ecovery")) { bad++; tally.Add("files " + Ls(dir)); break; } Thread.Sleep(50); continue; }
                        var w = Timed(60000, () => { for (var i = 0; i < 4; i++) { tried = acked + 1; Work.Batch(db, acked + 1); acked++; } });
                        if (w != "ok") tally.Add("write " + w);
                        var rb = Timed(60000, () => db.Rebuild());
                        tally.Add("rebuild " + rb);
                        if (rb != "ok") tally.Add("after failed rebuild: count " + Try(() => db.GetCollection("m").Count()));
                        var d = Timed(120000, () => db.Dispose()); if (d != "ok") tally.Add("dispose " + d);
                        string v = null; var c = 0;
                        for (var z = 0; z < 40; z++) { v = Work.Verify(file, acked, tried, out c); if (v == null || !v.StartsWith("OPEN")) break; Thread.Sleep(50); }
                        if (v != null) { bad++; tally.Add("verify " + v); if (v.Contains("ecovery")) { tally.Add("files " + Ls(dir)); var h = Crash.Restore(file); for (var z = 0; z < 40 && h == null; z++) { h = Work.Verify(file, acked, tried, out c); if (h == null) break; if (!h.StartsWith("OPEN")) break; Thread.Sleep(50); h = z == 39 ? h : null; } tally.Add("restored by hand: " + (h ?? "ok")); if (h != null) break; acked = c; } } else acked = c;
                        foreach (var old in Directory.GetFiles(dir, "*-backup*")) try { File.Delete(old); } catch { }
                    }
                    opens = s.Opens;
                }
                Say("scanner", "rebuild/" + share.ToString().Replace(", ", "+"), bad == 0 ? "PASS" : "FAIL", n + " rounds, " + opens + " foreign opens; " + tally);
            }
        }

        /// <summary>The same scanner during ordinary writes with frequent checkpoints, opens and closes.</summary>
        internal static void ScannerWrites()
        {
            foreach (var share in new[] { FileShare.ReadWrite | FileShare.Delete, FileShare.ReadWrite, FileShare.Read })
            {
                var file = Path.Combine(Dir("scanw" + (int)share), "t.db"); var tally = new Tally(); var bad = 0; var acked = 0; var tried = 0; var n = 0;
                using (new Follow(Path.GetDirectoryName(file), share, 40, f => true))
                {
                    var end = DateTime.UtcNow.AddSeconds(Budget / 3);
                    while (DateTime.UtcNow < end && bad < 3)
                    {
                        n++; LiteDatabase db = null;
                        var o = Timed(60000, () => { db = new LiteDatabase(file); Work.Setup(db); db.CheckpointSize = 20; }); if (o != "ok") tally.Add("open " + o);
                        if (o == "ok") { var w = Timed(60000, () => { for (var i = 0; i < 8; i++) { tried = acked + 1; Work.Batch(db, acked + 1); acked++; } }); if (w != "ok") tally.Add("write " + w); }
                        if (db != null) { var d = Timed(120000, () => db.Dispose()); if (d != "ok") tally.Add("dispose " + d); }
                        string v = null; var c = 0;
                        for (var z = 0; z < 40; z++) { v = Work.Verify(file, acked, tried, out c); if (v == null || !v.StartsWith("OPEN")) break; Thread.Sleep(50); }
                        if (v != null) { bad++; tally.Add("verify " + v); } else acked = c;
                    }
                }
                Say("scannerlog", "writes/" + share.ToString().Replace(", ", "+"), bad == 0 ? "PASS" : "FAIL", n + " opens, " + acked + " batches; " + tally);
            }
        }
    }
}
