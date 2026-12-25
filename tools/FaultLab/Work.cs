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
    /// <summary>
    /// The workload and its oracle. Batch k inserts 5 documents, deletes batch k-20, updates one document of batch k-3
    /// and sets the counter to k, in one transaction. After any crash the file must hold exactly the state after batch c,
    /// with c = the last acknowledged batch or the one that was running.
    /// </summary>
    internal static class Work
    {
        internal const int Keep = 20, Size = 5;

        internal static string Payload(int batch, int i, int rev)
        {
            var r = new Random(batch * 31 + i * 7 + rev * 1000003);
            var n = r.Next(10) == 0 ? r.Next(20000) : r.Next(1200);
            return new string((char)('a' + r.Next(26)), n) + "|" + batch + "|" + i + "|" + rev;
        }

        internal static void Setup(LiteDatabase db)
        {
            db.GetCollection("a").EnsureIndex("k");
            if (db.GetCollection("m").FindById(1) == null) db.GetCollection("m").Insert(new BsonDocument { ["_id"] = 1, ["c"] = 0 });
        }

        internal static void Batch(LiteDatabase db, int k)
        {
            var a = db.GetCollection("a");
            db.BeginTrans();
            try
            {
                for (var i = 0; i < Size; i++) a.Insert(Doc(k, i, 0));
                if (k > 3) a.Update(Doc(k - 3, 2, 1));
                if (k > Keep) for (var i = 0; i < Size; i++) a.Delete((k - Keep) * 10 + i);
                db.GetCollection("m").Update(new BsonDocument { ["_id"] = 1, ["c"] = k });
            }
            catch { try { db.Rollback(); } catch { } throw; }
            db.Commit();
        }

        private static BsonDocument Doc(int k, int i, int rev) => new BsonDocument { ["_id"] = k * 10 + i, ["k"] = "b" + k, ["p"] = Payload(k, i, rev) };

        /// <summary>Null when the state is exactly that of one batch; the batch is returned.</summary>
        internal static string Check(LiteDatabase db, int acked, int upTo, out int c)
        {
            c = 0;
            var m = db.GetCollection("m").FindById(1);
            var docs = db.GetCollection("a").FindAll().ToDictionary(x => x["_id"].AsInt32);
            if (m == null) return acked > 0 || docs.Count > 0 ? "LOST: counter document missing, acked " + acked + ", docs " + docs.Count : null;
            c = m["c"].AsInt32;
            if (c < acked) return "LOST: counter " + c + " < acknowledged " + acked;
            if (c > upTo) return "PHANTOM: counter " + c + " > last started " + upTo;
            var expected = 0;
            for (var k = Math.Max(1, c - Keep + 1); k <= c; k++)
            {
                for (var i = 0; i < Size; i++, expected++)
                {
                    if (!docs.TryGetValue(k * 10 + i, out var d)) return "LOST: document " + k + "/" + i + " at counter " + c;
                    if (d["p"].AsString != Payload(k, i, i == 2 && k <= c - 3 ? 1 : 0)) return "WRONG content of " + k + "/" + i + " at counter " + c;
                }
                if (db.GetCollection("a").Count("k = 'b" + k + "'") != Size) return "INDEX disagrees for batch " + k;
            }
            return docs.Count == expected ? null : "EXTRA documents: " + docs.Count + " instead of " + expected;
        }

        /// <summary>Open, check, close. Never throws.</summary>
        internal static string Verify(string file, int acked, int upTo, out int c, bool readOnly = false)
        {
            c = 0;
            LiteDatabase db = null;
            try
            {
                db = new LiteDatabase(new ConnectionString { Filename = file, ReadOnly = readOnly });
                return Check(db, acked, upTo, out c);
            }
            catch (Exception e) { return "OPEN/READ: " + Short(e); }
            finally { try { db?.Dispose(); } catch (Exception) { } }
        }
    }

    internal static class Child
    {
        private static readonly Stream Out = Console.OpenStandardOutput();
        private static void Ack(string s) { var b = System.Text.Encoding.ASCII.GetBytes(s + "\n"); Out.Write(b, 0, b.Length); Out.Flush(); }

        // child <mode> <file> <first batch> <seed> [extra connection string]
        internal static int Run(string[] a)
        {
            var file = a[2]; var k = int.Parse(a[3]); var rnd = new Random(int.Parse(a[4]));
            try
            {
                if (a[1] == "open") { using var o = new LiteDatabase(new ConnectionString { Filename = file }); Ack("opened " + o.GetCollection("m").Count()); return 0; }
                using var db = new LiteDatabase("Filename=" + file + ";" + (a.Length > 5 ? a[5] : ""));
                Work.Setup(db);
                db.CheckpointSize = a[1] == "single" ? 1000 : rnd.Next(4) == 0 ? 0 : rnd.Next(5, 120);
                Ack("ready");
                if (a[1] == "holdopen") { Thread.Sleep(int.Parse(a[3])); return 0; }
                for (; ; k++)
                {
                    Ack("try " + k);
                    Work.Batch(db, k);
                    Ack("ack " + k);
                    if (a[1] == "mix" && rnd.Next(12) == 0) { Ack("op checkpoint"); db.Checkpoint(); }
                    if (a[1] == "rebuild" && rnd.Next(4) == 0) { Ack("op rebuild"); db.Rebuild(); Ack("rebuilt"); }
                }
            }
            catch (Exception e) { Ack("err " + Short(e)); return 3; }
        }
    }

    /// <summary>A child writer whose acknowledgements the parent collects.</summary>
    internal sealed class Writer : IDisposable
    {
        internal readonly Process P;
        internal volatile int Acked, Tried;
        internal volatile string Error, Op = "";
        private readonly ManualResetEvent _ready = new ManualResetEvent(false), _eof = new ManualResetEvent(false);

        internal Writer(string mode, string file, int first, int seed, int acked, string cs = "")
        {
            Acked = acked; Tried = first - 1;
            P = Start("child", mode, file, first.ToString(), seed.ToString(), cs);
            P.OutputDataReceived += (s, e) =>
            {
                var d = e.Data;
                if (d == null) { _ready.Set(); _eof.Set(); return; }
                if (d == "ready") _ready.Set();
                else if (d.StartsWith("ack ")) { Acked = int.Parse(d.Substring(4)); Op = ""; }
                else if (d.StartsWith("try ")) { Tried = int.Parse(d.Substring(4)); Op = "batch"; }
                else if (d.StartsWith("op ")) Op = d.Substring(3);
                else if (d.StartsWith("err ")) { Error = d.Substring(4); _ready.Set(); }
            };
            P.ErrorDataReceived += (s, e) => { if (e.Data != null) Error = (Error ?? "") + " stderr:" + e.Data; };
            P.BeginOutputReadLine(); P.BeginErrorReadLine();
        }

        internal bool Ready(int ms) => _ready.WaitOne(ms) && Error == null;
        internal void Kill() { try { P.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } }
        internal bool Drain(int ms) => P.WaitForExit(ms) && _eof.WaitOne(ms);
        public void Dispose() { this.Kill(); P.WaitForExit(20000); P.Dispose(); }
    }
}
