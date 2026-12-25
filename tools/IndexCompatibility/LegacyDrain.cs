using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.Engine;

/// <summary>
/// 5.0.21 ends without closing, the current engine is killed while it copies the 5.x log into the data
/// file, 5.0.21 goes on with the files and ends without closing again, the current engine opens them.
/// Every process here is killed, never closed. scripts/test-index-compatibility.py runs the steps.
/// </summary>
internal static class LegacyDrain
{
    private const int First = 40;
    private const int Second = 40;

    internal static void Run(string mode, string filename, string password, int stop)
    {
        var settings = new ConnectionString { Filename = filename, Password = password };
        if (mode == "drain-seed")
        {
            var db = new LiteDatabase(settings);
            db.CheckpointSize = 0;
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("n");
            rows.Insert(Enumerable.Range(0, First).Select(Row));
            db.Checkpoint();
            for (var i = 0; i < First; i++) rows.Update(Changed(i, 1));
            Kill();
        }
        else if (mode == "drain-continue")
        {
            var db = new LiteDatabase(settings);
            Check(db, 1, First, 0);
            var rows = db.GetCollection("rows");
            rows.Insert(Enumerable.Range(First, Second).Select(Row));
            for (var i = 0; i < First; i += 2) rows.Update(Changed(i, 2));
            db.UserVersion = 77;
            Kill();
        }
#if !LEGACY
        else if (mode == "drain-stop")
        {
            // The process ends at a write of the data file, or when the log is emptied (stop < 0).
            var writes = 0;
            var log = Path.ChangeExtension(filename, null) + "-log.db";
            using (var data = new StoppingFile(filename, () => { if (writes++ == stop) Kill(); }, () => { }))
            using (var wal = new StoppingFile(log, () => { }, () => { if (stop < 0) Kill(); }))
            using (new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = wal, Password = password }))) { }
            throw new Exception($"The open needed only {writes} writes of the data file, no process end at {stop}");
        }
        else if (mode == "drain-verify")
        {
            settings.ReadOnly = true;
            settings.LegacyIndexScan = true;
            var before = Files(filename);
            using (var db = new LiteDatabase(settings)) Check(db, 2, First + Second, 77);
            if (Files(filename) != before) throw new Exception("A read-only open changed the files");
            settings.ReadOnly = false;
            settings.LegacyIndexScan = false;
            for (var open = 0; open < 2; open++)
                using (var db = new LiteDatabase(settings)) Check(db, 2, First + Second, 77);
            Console.WriteLine($"{Path.GetFileName(filename)}: every commit of both 5.0.21 sessions is there");
        }
#endif
        else throw new ArgumentException(mode);
    }

    private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["n"] = 0, ["pad"] = new string('x', 1500) };

    private static BsonDocument Changed(int id, int value)
    {
        var row = Row(id);
        row["n"] = value;
        return row;
    }

    private static void Check(LiteDatabase db, int session, int count, int userVersion)
    {
        var rows = db.GetCollection("rows");
        var all = rows.FindAll().ToArray();
        var wrong = all.Count(x => x["n"].AsInt32 != (x["_id"] >= First ? 0 : session == 2 && x["_id"].AsInt32 % 2 == 0 ? 2 : 1));
        if (all.Length != count || wrong != 0 || db.UserVersion != userVersion || rows.Count(Query.EQ("n", 1)) != all.Count(x => x["n"] == 1))
            throw new Exception($"Lost commits: {all.Length} of {count} documents, {wrong} with an old value, user version {db.UserVersion}");
    }

    private static string Files(string filename) => string.Join("|", new[] { filename, Path.ChangeExtension(filename, null) + "-log.db" }
        .Select(x => File.Exists(x) ? Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(x))) : "none"));

    private static void Kill()
    {
        Console.WriteLine("killed");
        Console.Out.Flush();
        Process.GetCurrentProcess().Kill();
        System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
    }

#if !LEGACY
    private sealed class StoppingFile : FileStream
    {
        private readonly Action _write;
        private readonly Action _empty;

        // No buffer: a write that was made is in the file when the process ends.
        internal StoppingFile(string path, Action write, Action empty)
            : base(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1) => (_write, _empty) = (write, empty);

        public override void Write(byte[] buffer, int offset, int count)
        {
            _write();
            base.Write(buffer, offset, count);
        }

        public override void SetLength(long value)
        {
            if (value <= 8192) _empty(); // an encrypted file keeps its first page, the salt
            base.SetLength(value);
        }
    }
#endif
}
