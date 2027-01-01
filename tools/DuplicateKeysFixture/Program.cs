using System;
using System.Globalization;
using System.IO;
using System.Linq;
using LiteDB;

// Writes collisions.db and collisions-encrypted.db of DuplicateKeys_4_1_4.zip with the LiteDB 4.1.4 package:
// keys that v4 keeps apart and that are equal in a case-insensitive v5 file (#2823). Also writes names.db of
// Names_4_1_4.zip: names, fields and index keys that v4 accepts and the current version does not.
if (args.Length != 1) throw new ArgumentException("Usage: DuplicateKeysFixture <empty output directory>");

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Directory.CreateDirectory(args[0]);

foreach (var (name, password) in new[] { ("collisions.db", null), ("collisions-encrypted.db", "v4-secret") })
{
    Write(Path.Combine(args[0], name), password);
    Print(Path.Combine(args[0], name), password);
}

WriteNames(Path.Combine(args[0], "names.db"));
Print(Path.Combine(args[0], "names.db"), null);

static void WriteNames(string file)
{
    if (File.Exists(file)) throw new IOException($"{file} already exists");

    using (var db = new LiteDatabase($"filename={file};journal=false"))
    {
        // collection names; "my_data" and "_files" are what two of the others would become
        foreach (var name in new[] { "my-data", "my_data", "2019", "-files", "-rebuild-errors", "Gr\u00fcn-1" })
        {
            db.GetCollection(name).Insert(new BsonDocument { ["_id"] = name + " id", ["name"] = name });
        }

        // fields with a dash: "first" minus "name" in the current version
        var fields = db.GetCollection("fields");
        fields.EnsureIndex("first-name", true);
        fields.EnsureIndex("2nd");
        fields.EnsureIndex("\u00e4");
        fields.EnsureIndex("root", "$first-name");
        fields.EnsureIndex("path", "$.list[*].sub-key");
        fields.EnsureIndex("text", @"$.first-name + '\n-$.x'");
        fields.EnsureIndex("minus", "$.n--1");
        for (var i = 1; i <= 3; i++)
        {
            fields.Insert(new BsonDocument
            {
                ["_id"] = i, ["first-name"] = "first" + i, ["2nd"] = "second" + i, ["\u00e4"] = "umlaut" + i, ["n"] = i,
                ["list"] = new BsonArray { new BsonDocument { ["sub-key"] = "x" + i }, new BsonDocument { ["sub-key"] = "y" + i } }
            });
        }

        // index names that become equal without their special characters or behind 32 letters
        var indexes = db.GetCollection("indexes");
        var longName = new string('L', 32);
        indexes.EnsureIndex("Address.City");
        indexes.EnsureIndex("AddressCity");
        indexes.EnsureIndex("first_name");
        indexes.EnsureIndex("firstname");
        indexes.EnsureIndex(longName + "a");
        indexes.EnsureIndex(longName + "b");
        indexes.Insert(new BsonDocument
        {
            ["_id"] = 1, ["Address"] = new BsonDocument { ["City"] = "nested" }, ["AddressCity"] = "flat",
            ["first_name"] = "underscore", ["firstname"] = "plain", [longName + "a"] = "a", [longName + "b"] = "b"
        });

        // keys that are not accepted in an index any more
        var limits = db.GetCollection("limits");
        limits.EnsureIndex("value");
        limits.EnsureIndex("other");
        limits.Insert(new BsonDocument { ["_id"] = 1, ["value"] = BsonValue.MinValue, ["other"] = "a" });
        limits.Insert(new BsonDocument { ["_id"] = 2, ["value"] = BsonValue.MaxValue, ["other"] = "b" });
        limits.Insert(new BsonDocument { ["_id"] = 3, ["value"] = 5, ["other"] = "c" });
    }
}

static void Write(string file, string password)
{
    if (File.Exists(file)) throw new IOException($"{file} already exists");

    using (var db = new LiteDatabase($"filename={file};journal=false" + (password == null ? "" : $";password={password}")))
    {
        // _id values that differ only in case; the second pair needs extend pages
        var rows = db.GetCollection("rows");
        rows.Insert(new BsonDocument { ["_id"] = "azAZ09", ["n"] = 1 });
        rows.Insert(new BsonDocument { ["_id"] = "azaz09", ["n"] = 2 });
        rows.Insert(new BsonDocument { ["_id"] = "BIG", ["n"] = 3, ["payload"] = new string('U', 20000) });
        rows.Insert(new BsonDocument { ["_id"] = "big", ["n"] = 4, ["payload"] = new string('l', 20000) });
        rows.Insert(new BsonDocument { ["_id"] = "single", ["n"] = 5 });

        // unique secondary indexes: Email collides, Code does not
        var users = db.GetCollection("users");
        users.EnsureIndex("Email", true);
        users.EnsureIndex("Code", true);
        users.Insert(new BsonDocument { ["_id"] = 1, ["Email"] = "Ann@example.org", ["Code"] = "a" });
        users.Insert(new BsonDocument { ["_id"] = 2, ["Email"] = "ann@example.org", ["Code"] = "b" });
        users.Insert(new BsonDocument { ["_id"] = 3, ["Email"] = "bob@example.org", ["Code"] = "c" });

        // a unique index with several keys per document, which v5 does not support
        var tagged = db.GetCollection("tagged");
        tagged.EnsureIndex("Tags", "$.Tags[*]", true);
        tagged.Insert(new BsonDocument { ["_id"] = 1, ["Tags"] = new BsonArray { "x", "y" } });
        tagged.Insert(new BsonDocument { ["_id"] = 2, ["Tags"] = new BsonArray { "z" } });

        // the encrypted file stays small without them: its content does not compress
        if (password != null) return;

        // stored files: once the lower case id has more chunks, once the upper case id
        Upload(db, "docs/Report.txt", 1, 300_000);
        Upload(db, "docs/report.txt", 2, 900_000);
        Upload(db, "docs/PHOTO.png", 3, 900_000);
        Upload(db, "docs/photo.png", 4, 300_000);
        Upload(db, "docs/single.bin", 5, 600_000);
    }
}

static void Print(string file, string password)
{
    using (var db = new LiteDatabase($"filename={file};journal=false" + (password == null ? "" : $";password={password}")))
    {
        foreach (var name in db.GetCollectionNames().OrderBy(x => x, StringComparer.Ordinal))
        {
            Console.WriteLine($"{Path.GetFileName(file)} {name}: {string.Join(", ", db.GetCollection(name).FindAll().Select(x => x["_id"].ToString()))}");
        }
    }
}

// The content of byte i is seed + i / 1000, so every chunk of every file is different.
static void Upload(LiteDatabase db, string id, int seed, int length)
{
    var content = new byte[length];
    for (var i = 0; i < length; i++) content[i] = (byte)(seed + i / 1000);
    db.FileStorage.Upload(id, Path.GetFileName(id), new MemoryStream(content));
}
