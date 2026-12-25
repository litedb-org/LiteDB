using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using LiteDB;

// Capture while open: disposal would checkpoint the WAL-only second row.
// Neither the released data nor WAL bytes are patched after generation.
// With "large" as second argument, 400 rows of about 1 KB exist only in the WAL: a reader
// has to come back to the log after its first rows. The "closed-" data files hold the same rows
// after the checkpoint of a clean close, which leaves no log.
internal static class Program
{
    private static void Main(string[] args)
    {
        var large = args.Length > 1 && args[1] == "large";
        using var zip = ZipFile.Open(args[0], ZipArchiveMode.Create);
        foreach (var password in new[] { null, "wal-secret" })
        {
            using var data = new MemoryStream();
            using var log = new MemoryStream();
            using var db = new LiteDatabase(new LiteDB.Engine.LiteEngine(new LiteDB.Engine.EngineSettings
                { DataStream = data, LogStream = log, Password = password, Collation = Collation.Binary }));
            db.CheckpointSize = 0;
            var rows = db.GetCollection("rows");
            if (large)
            {
                db.Checkpoint();
                rows.Insert(Enumerable.Range(1, 400).Select(id => new BsonDocument
                    { ["_id"] = id, ["value"] = id * 7, ["pad"] = new string('x', 1000) }));
            }
            else
            {
                rows.Insert(new BsonDocument { ["_id"] = 1, ["value"] = 7 });
                db.Checkpoint();
                rows.Insert(new BsonDocument { ["_id"] = 2, ["value"] = 8 });
            }
            if (rows.Count() != (large ? 400 : 2) || log.Length <= (password == null ? 0 : 8192))
                throw new Exception("Expected every row and a nonempty legacy WAL");
            var name = password == null ? "plain" : "encrypted";
            using (var target = zip.CreateEntry(name + ".db").Open()) data.WriteTo(target);
            using (var target = zip.CreateEntry(name + "-log.db").Open()) log.WriteTo(target);
            if (!large) continue;
            db.Checkpoint();
            using (var target = zip.CreateEntry("closed-" + name + ".db").Open()) data.WriteTo(target);
        }
    }
}
