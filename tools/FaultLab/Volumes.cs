using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB;
using static FaultLab.Program;

namespace FaultLab
{
    /// <summary>A small volume of its own: VHD with diskpart, .dmg with hdiutil, loop device on Linux.</summary>
    internal sealed class Volume
    {
        internal static readonly List<Volume> All = new List<Volume>();
        private static int _count;
        internal readonly string Image, Mount; internal readonly string Fs; private bool _on; private readonly char _letter;

        internal Volume(string fs, int mb)
        {
            Fs = fs; var id = ++_count;
            if (Win)
            {
                _letter = (char)('H' + id % 8); Image = Path.Combine(Root, "v" + id + ".vhd"); Mount = _letter + ":\\";
                DiskPart("create vdisk file=\"" + Image + "\" maximum=" + mb + " type=fixed\nselect vdisk file=\"" + Image + "\"\nattach vdisk\ncreate partition primary\nformat fs=" + fs + " quick label=FL\nassign letter=" + _letter);
            }
            else if (Mac)
            {
                Image = Path.Combine(Root, "v" + id + ".dmg"); Mount = Dir("mnt" + id);
                Tool("hdiutil", "create -size " + mb + "m -fs \"" + fs + "\" -volname FL" + id + " -type UDIF \"" + Image + "\"");
                Tool("hdiutil", "attach \"" + Image + "\" -nobrowse -mountpoint \"" + Mount + "\"");
            }
            else
            {
                Image = Path.Combine(Root, "v" + id + ".img"); Mount = Dir("mnt" + id);
                Tool("truncate", "-s " + mb + "M \"" + Image + "\""); Tool("mkfs." + fs, (fs == "ext4" ? "-q " : "") + "\"" + Image + "\""); Tool("mount", "-o loop \"" + Image + "\" \"" + Mount + "\"");
            }
            _on = true; All.Add(this);
        }
        internal Volume(string image, string mount, string fs) { Image = image; Mount = mount; Fs = fs; Directory.CreateDirectory(mount); this.Attach(); All.Add(this); }

        internal static string DiskPart(string script)
        {
            var f = Path.Combine(Root, "dp-" + Guid.NewGuid().ToString("N") + ".txt"); File.WriteAllText(f, script + "\n");
            for (var i = 0; ; i++) try { return Tool("diskpart.exe", "/s \"" + f + "\""); } catch (Exception) when (i < 2) { Thread.Sleep(2000); }
        }

        internal void Detach(bool force)
        {
            if (!_on) return;
            if (Win) DiskPart("select vdisk file=\"" + Image + "\"\ndetach vdisk");
            else if (Mac) for (var i = 0; ; i++) try { Tool("hdiutil", "detach \"" + Mount + "\"" + (force ? " -force" : "")); break; } catch (Exception) when (i < 5) { Thread.Sleep(1000); force = true; }
            else Tool("umount", (force ? "-l " : "") + "\"" + Mount + "\"");
            _on = false;
        }

        internal void Attach()
        {
            if (Win)
            {
                DiskPart("select vdisk file=\"" + Image + "\"\nattach vdisk");
                for (var i = 0; i < 20 && !Directory.Exists(Mount); i++) Thread.Sleep(250);
                if (!Directory.Exists(Mount)) DiskPart("select vdisk file=\"" + Image + "\"\nselect partition 1\nassign letter=" + _letter);
                for (var i = 0; i < 20 && !Directory.Exists(Mount); i++) Thread.Sleep(250);
            }
            else if (Mac) Tool("hdiutil", "attach \"" + Image + "\" -nobrowse -mountpoint \"" + Mount + "\"");
            else Tool("mount", "-o loop \"" + Image + "\" \"" + Mount + "\"");
            _on = true;
        }
        internal void Destroy() { try { this.Detach(true); File.Delete(Image); } catch (Exception e) { Say("volume", Fs, "INFO", "clean up: " + Short(e)); } }
    }

    internal static class Volumes
    {
        internal static void CleanUp() { foreach (var v in Volume.All) v.Destroy(); }
        private static string[] Systems => Win ? new[] { "ntfs", "exfat", "fat32" } : Mac ? new[] { "APFS", "HFS+", "ExFAT", "MS-DOS FAT32" } : new[] { "ext4", "vfat" };

        private static void Each(string scenario, int mb, string[] systems, Action<Volume> run)
        {
            foreach (var fs in systems)
            {
                Volume v = null;
                try { v = new Volume(fs, mb); } catch (Exception e) { Say(scenario, fs, "SKIP", "no volume: " + Short(e)); continue; }
                try { run(v); } catch (Exception e) { Say(scenario, fs, "FAIL", "harness: " + e); }
                v.Destroy();
            }
        }

        // Fills the volume and leaves about `leave` bytes.
        private static void Ballast(string dir, long leave)
        {
            using var f = new FileStream(Path.Combine(dir, "ballast.bin"), FileMode.Create, FileAccess.Write, FileShare.None, 1);
            var b = new byte[1 << 20]; long size = 0;
            foreach (var step in new[] { 1 << 20, 1 << 16, 4096, 512 })
                while (true) { try { f.Write(b, 0, step); f.Flush(true); size += step; } catch (IOException) { try { f.SetLength(size); f.Position = size; } catch (IOException) { } break; } }
            try { f.SetLength(Math.Max(0, size - leave)); f.Flush(true); } catch (IOException) { }
        }

        internal static void Full() => Each("full", 48, Win ? new[] { "ntfs", "exfat" } : Mac ? new[] { "APFS", "HFS+", "ExFAT" } : Systems, vol =>
        {
            var file = Path.Combine(vol.Mount, "t.db"); var rnd = new Random(9); var tally = new Tally(); var acked = 0; var tried = 0; var bad = 0; var n = 0;
            using (var db = new LiteDatabase(file)) Work.Setup(db);
            var end = DateTime.UtcNow.AddSeconds(Budget);
            while (DateTime.UtcNow < end && bad < 3)
            {
                n++;
                var db = new LiteDatabase(file); db.CheckpointSize = rnd.Next(3) == 0 ? 0 : rnd.Next(5, 200);
                for (var i = rnd.Next(5); i > 0; i--) { Work.Batch(db, acked + 1); acked++; }
                Ballast(vol.Mount, rnd.Next(3) == 0 ? rnd.Next(16384) : rnd.Next(300000));
                string e = "none";
                for (var i = 0; i < 400; i++) { tried = acked + 1; e = Try(() => Work.Batch(db, acked + 1)); if (e != "ok") break; acked++; }
                tally.Add("write: " + Clean(e));
                // The same connection after the failure.
                string next = null; var st = Try(() => next = Work.Check(db, acked, tried, out _)); tally.Add("then read: " + Clean(st == "ok" ? next ?? "ok" : st));
                if (st == "ok" && next != null) { bad++; Say("full", vol.Fs + "/round" + n, "FAIL", "same connection: " + next); }
                var d = Timed(60000, db.Dispose); if (d != "ok") tally.Add("dispose: " + Clean(d));
                var held = Work.Verify(file, acked, tried, out var c);
                tally.Add("reopen while full: " + Clean(held ?? "ok"));
                if (held != null && !held.StartsWith("OPEN")) { bad++; Say("full", vol.Fs + "/round" + n, "FAIL", "while full: " + held); }
                File.Delete(Path.Combine(vol.Mount, "ballast.bin"));
                var v = Work.Verify(file, acked, tried, out c);
                if (v != null) { bad++; Say("full", vol.Fs + "/round" + n, "FAIL", v + " acked " + acked + " tried " + tried + " | " + Ls(vol.Mount)); if (v.StartsWith("OPEN")) break; }
                if (c > acked) tally.Add("reported failed but kept");
                acked = c;
            }
            Say("full", vol.Fs, bad == 0 ? "PASS" : "FAIL", n + " rounds, " + acked + " batches; " + tally);
        });
        private static string Clean(string s) { s = System.Text.RegularExpressions.Regex.Replace(s, "'[^']*'|[0-9]{4,}", "#"); return s.Length > 130 ? s.Substring(0, 130) : s; }

        internal static void FullOps() => Each("fullops", 48, Win ? new[] { "ntfs", "exfat" } : Mac ? new[] { "APFS", "ExFAT" } : new[] { "ext4" }, vol =>
        {
            foreach (var op in new[] { "rebuild", "index", "sort", "drop", "checkpoint", "open-crashed", "create" })
                foreach (var leave in new[] { 0, 100000, 1500000 })
                {
                    var file = Path.Combine(vol.Mount, "t.db"); var log = new List<string>();
                    foreach (var f in Directory.GetFiles(vol.Mount)) File.Delete(f);
                    int acked = 25, tried = 25;
                    var db = new LiteDatabase(file); Work.Setup(db); for (var k = 1; k <= 25; k++) Work.Batch(db, k);
                    db.GetCollection("big").InsertBulk(Enumerable.Range(1, 1500).Select(i => new BsonDocument { ["_id"] = i, ["k"] = (i * 7919 % 1500).ToString("D6") + new string('k', 900), ["p"] = new string('x', 4000) }));
                    db.Checkpoint(); db.CheckpointSize = 0;
                    db.GetCollection("big").UpdateMany("{ p: 'y' + p }", "_id < 200");
                    if (op == "open-crashed")
                    {
                        db.Dispose();
                        using (var w = new Writer("single", file, 26, 1, 25)) { w.Ready(30000); while (w.Acked < 40 && w.Error == null) Thread.Sleep(5); w.Kill(); w.Drain(20000); acked = w.Acked; tried = w.Tried; }
                        db = null;
                    }
                    Ballast(vol.Mount, leave);
                    var r = Timed(60000, () =>
                    {
                        switch (op)
                        {
                            case "rebuild": db.Rebuild(); break;
                            case "index": db.GetCollection("big").EnsureIndex("k"); break;
                            case "sort": if (db.GetCollection("big").Query().OrderBy("k").ToList().Count != 1500) throw new Exception("wrong count"); break;
                            case "drop": db.DropCollection("big"); break;
                            case "checkpoint": db.Checkpoint(); break;
                            case "open-crashed": db = new LiteDatabase(file); break;
                            case "create": using (var o = new LiteDatabase(Path.Combine(vol.Mount, "new.db"))) Work.Setup(o); break;
                        }
                    });
                    log.Add(op + "=" + r);
                    if (db != null) { log.Add("read=" + Try(() => { var x = Work.Check(db, acked, tried, out _); if (x != null) throw new Exception(x); })); log.Add("dispose=" + Timed(60000, () => db.Dispose())); }
                    var files = Ls(vol.Mount);
                    var held = Work.Verify(file, acked, tried, out _); log.Add("reopen full=" + (held ?? "ok"));
                    if (op == "create") log.Add("open new full=" + Try(() => { using var o = new LiteDatabase(Path.Combine(vol.Mount, "new.db")); }));
                    File.Delete(Path.Combine(vol.Mount, "ballast.bin"));
                    var v = Work.Verify(file, acked, tried, out _) ?? Big(file, op == "drop");
                    if (op == "create") { var n = Try(() => { using var o = new LiteDatabase(Path.Combine(vol.Mount, "new.db")); Work.Setup(o); }); log.Add("open new freed=" + n); if (n != "ok") v = v ?? "NEW FILE unusable"; }
                    Say("fullops", vol.Fs + "/" + op + "/" + leave, v == null ? "PASS" : "FAIL", string.Join(" ", log) + " | freed: " + (v ?? "ok") + " | " + files);
                }
        });

        private static string Big(string file, bool mayBeGone)
        {
            try
            {
                using var db = new LiteDatabase(file); var c = db.GetCollection("big");
                var all = c.FindAll().ToList(); if (all.Count == 0 && mayBeGone) return null;
                if (all.Count != 1500) return "LOST: big has " + all.Count;
                foreach (var d in all) if (d["p"].AsString != (d["_id"] < 200 ? "y" : "") + new string('x', 4000)) return "WRONG big " + d["_id"];
                return null;
            }
            catch (Exception e) { return "BIG: " + Short(e); }
        }

        /// <summary>The device goes away under a running writer. Everything acknowledged was synced, so it must be there when the device is back.</summary>
        internal static void Detach()
        {
            if (!Win && !Mac) { Say("detach", "-", "SKIP", "no forced detach here"); return; }
            Each("detach", 64, Systems, vol =>
            {
                foreach (var durable in new[] { true, false })
                {
                    var file = Path.Combine(vol.Mount, "d" + durable + ".db"); var rnd = new Random(3); var tally = new Tally(); var acked = 0; var next = 1; var bad = 0; var n = 0;
                    var end = DateTime.UtcNow.AddSeconds(durable ? Budget : Budget / 3);
                    while (DateTime.UtcNow < end && bad < 3)
                    {
                        n++;
                        using (var w = new Writer("mix", file, next, rnd.Next(), acked, durable ? "" : "Durable Commits=false"))
                        {
                            if (!w.Ready(30000)) tally.Add("child: " + Clean(w.Error ?? "not ready"));
                            Thread.Sleep(rnd.Next(100, 900));
                            vol.Detach(true);
                            if (!w.P.WaitForExit(20000)) tally.Add("writer still running after the loss in " + w.Op);
                            w.Kill(); w.Drain(20000);
                            tally.Add("writer: " + Clean(w.Error ?? "-"));
                            acked = w.Acked; var tried = w.Tried;
                            vol.Attach();
                            var v = Work.Verify(file, acked, tried, out var c);
                            if (v != null && durable) { bad++; Say("detach", vol.Fs + "/round" + n, "FAIL", v + " acked " + acked + " tried " + tried + " | " + Ls(vol.Mount)); if (v.StartsWith("OPEN") || c == 0) break; }
                            else if (v != null) { tally.Add("without durable commits: " + Clean(v)); if (c == 0) break; }
                            acked = c; next = c + 1;
                        }
                    }
                    Say("detach", vol.Fs + (durable ? "/durable" : "/not-durable (control)"), bad == 0 ? "PASS" : "FAIL", n + " losses, " + acked + " batches; " + tally);
                }
            });
        }

        /// <summary>macOS: atomic clones of the disk image while the writer runs, each what a power cut would leave.</summary>
        internal static void Snapshot()
        {
            if (!Mac) { Say("snapshot", "-", "SKIP", "macOS only"); return; }
            Each("snapshot", 64, new[] { "APFS", "HFS+", "ExFAT" }, vol =>
            {
                foreach (var durable in new[] { true, false })
                {
                    var name = "s" + durable + ".db"; var shots = new List<(string image, int acked)>(); var tally = new Tally(); var bad = 0;
                    var rnd = new Random(4); int count = Math.Max(6, (int)(Budget / 3));
                    using (var w = new Writer("mix", Path.Combine(vol.Mount, name), 1, 11, 0, durable ? "" : "Durable Commits=false"))
                    {
                        w.Ready(30000);
                        for (var i = 0; i < count && w.Error == null; i++)
                        {
                            Thread.Sleep(rnd.Next(20, 300)); var a = w.Acked; var image = Path.Combine(Root, "shot-" + durable + i + "-" + Guid.NewGuid().ToString("N") + ".dmg");
                            Tool("cp", "-c \"" + vol.Image + "\" \"" + image + "\""); shots.Add((image, a));
                        }
                        if (w.Error != null) tally.Add("writer: " + w.Error);
                        w.Kill(); w.Drain(20000);
                    }
                    vol.Detach(true);
                    foreach (var (image, acked) in shots)
                    {
                        Volume s;
                        try { s = new Volume(image, Dir("shot"), vol.Fs); } catch (Exception e) { tally.Add("image does not mount: " + Clean(Short(e))); continue; }
                        var v = Work.Verify(Path.Combine(s.Mount, name), acked, int.MaxValue, out var c);
                        tally.Add(v == null ? "ok" : Clean(v));
                        if (v != null && durable) { bad++; Say("snapshot", vol.Fs, "FAIL", v + " acked " + acked + " | " + Ls(s.Mount)); }
                        s.Destroy(); Volume.All.Remove(s);
                    }
                    vol.Attach();
                    Say("snapshot", vol.Fs + (durable ? "/durable" : "/not-durable (control)"), bad == 0 ? "PASS" : "FAIL", shots.Count + " images, up to batch " + (shots.Count > 0 ? shots.Last().acked : 0) + "; " + tally);
                }
            });
        }

        internal static void KillNtfs() => Each("ntfskill", 64, Win ? new[] { "ntfs" } : new[] { "ext4" }, vol => { Crash.Rounds("ntfskill", "single", vol.Mount, "", 0.5); });
        internal static void Kill() => Each("volkill", 64, Systems.Skip(1).ToArray(), vol => Crash.Rounds("volkill-" + vol.Fs, "mix", vol.Mount, "", 0.5));
    }
}
