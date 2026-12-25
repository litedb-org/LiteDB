using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;

namespace LiteDB.Tests
{
    /// <summary>
    /// The content of LegacyLogs_5_0_6_to_5_0_21.zip. tools/LegacyLogFixtures compiles this file too:
    /// a released 5.x package writes the content with <see cref="WriteBase"/> and <see cref="WriteLog"/>
    /// and has to read exactly <see cref="Expected"/> back from the crashed pair before it is packed.
    /// Only API that every 5.0.x release has may be used here.
    /// </summary>
    internal static class LegacyLogContent
    {
        internal const string Archive = "LegacyLogs_5_0_6_to_5_0_21.zip";
        internal const string Password = "wal-secret";
        internal static readonly string[] Versions = { "5.0.6", "5.0.9", "5.0.12", "5.0.17", "5.0.21" };

        /// <summary>The state of the last checkpoint: what the data file holds without its log.</summary>
        internal static void WriteBase(LiteDatabase db)
        {
            var items = db.GetCollection("items");
            items.EnsureIndex("code", "$.code", true);
            items.EnsureIndex("lower", "LOWER($.name)");
            items.EnsureIndex("tags", "$.tags[*]");
            items.EnsureIndex("dropped", "$.group");
            items.Insert(Enumerable.Range(1, 40).Select(id => Item(id, "base")));
            db.GetCollection("gone").Insert(Enumerable.Range(1, 5).Select(id => new BsonDocument { ["_id"] = id }));
            Upload(db, "kept", 9000);
            Upload(db, "removed", 9000);
            db.UserVersion = 1;
        }

        /// <summary>Every commit here is in the log only.</summary>
        internal static void WriteLog(LiteDatabase db)
        {
            var items = db.GetCollection("items");
            items.Insert(Enumerable.Range(41, 20).Select(id => Item(id, "log")));
            items.Update(Enumerable.Range(10, 6).Select(id => Item(id, "updated")));
            items.DeleteMany("$._id BETWEEN 20 AND 22");
            items.DropIndex("dropped");
            items.EnsureIndex("price", "$.price");
            db.DropCollection("gone");

            // One transaction over two collections.
            db.BeginTrans();
            items.Update(Item(1, "updated"));
            var fresh = db.GetCollection("fresh");
            fresh.Insert(Enumerable.Range(1, 12).Select(Fresh));
            db.Commit();
            fresh.EnsureIndex("key", "$.key", true);

            Upload(db, "added", 20000);
            db.FileStorage.Delete("removed");
            db.UserVersion = 7;
        }

        /// <summary>Left open when the files are copied, after its pages went to the log.</summary>
        internal static void WriteUncommitted(LiteDatabase db)
        {
            db.BeginTrans();
            db.GetCollection("items").Insert(Enumerable.Range(900, 6).Select(id => Item(id, "uncommitted")));
            db.GetCollection("items").Delete(2);
            db.GetCollection("uncommitted").Insert(new BsonDocument { ["_id"] = 1 });
        }

        internal static string[] Expected()
        {
            var updated = new HashSet<int>(Enumerable.Range(10, 6).Concat(new[] { 1 }));
            var items = Enumerable.Range(1, 60).Where(id => id < 20 || id > 22)
                .Select(id => Item(id, updated.Contains(id) ? "updated" : id > 40 ? "log" : "base")).ToArray();
            var fresh = Enumerable.Range(1, 12).Select(Fresh).ToArray();
            var lines = new List<string> { "collections:_chunks,_files,fresh,items", "user_version:7" };
            lines.AddRange(items.Select(x => "items:" + JsonSerializer.Serialize(x)));
            lines.AddRange(fresh.Select(x => "fresh:" + JsonSerializer.Serialize(x)));
            lines.AddRange(new[] { "index:fresh/_id/$._id/True", "index:fresh/key/$.key/True", "index:items/_id/$._id/True",
                "index:items/code/$.code/True", "index:items/lower/LOWER($.name)/False", "index:items/price/$.price/False", "index:items/tags/$.tags[*]/False" });
            // What walking each index has to give: every key once, in order, with its document.
            lines.Add(Walk("items", "code", items, x => new[] { x["code"].AsString }));
            lines.Add(Walk("items", "lower", items, x => new[] { x["name"].AsString.ToLowerInvariant() }));
            lines.Add(Walk("items", "price", items, x => new[] { x["price"].AsDecimal.ToString("0000.0", System.Globalization.CultureInfo.InvariantCulture) }));
            lines.Add(Walk("fresh", "key", fresh, x => new[] { x["key"].AsString }));
            lines.AddRange(TagValues.Select(tag => "tag:" + tag + "=" + Ids(items.Where(x => x["tags"].AsArray.Any(t => t.AsString == tag)))));
            lines.Add("file:added=" + Convert.ToBase64String(Bytes("added", 20000)));
            lines.Add("file:kept=" + Convert.ToBase64String(Bytes("kept", 9000)));
            return lines.ToArray();
        }

        internal static string[] Read(LiteDatabase db)
        {
            var lines = new List<string>
            {
                "collections:" + string.Join(",", db.GetCollectionNames().OrderBy(x => x, StringComparer.Ordinal)),
                "user_version:" + db.UserVersion
            };
            foreach (var name in new[] { "items", "fresh" })
                lines.AddRange(db.GetCollection(name).FindAll().ToArray().OrderBy(x => x["_id"].AsInt32).Select(x => name + ":" + JsonSerializer.Serialize(x)));
            lines.AddRange(db.GetCollection("$indexes").FindAll().ToArray()
                .Where(x => !x["collection"].AsString.StartsWith("_", StringComparison.Ordinal))
                .Select(x => "index:" + x["collection"].AsString + "/" + x["name"].AsString + "/" + x["expression"].AsString + "/" + x["unique"].AsBoolean)
                .OrderBy(x => x, StringComparer.Ordinal));
            lines.Add(Indexed(db, "items", "code", "$.code"));
            lines.Add(Indexed(db, "items", "lower", "LOWER($.name)"));
            lines.Add(Indexed(db, "items", "price", "$.price"));
            lines.Add(Indexed(db, "fresh", "key", "$.key"));
            foreach (var tag in TagValues)
            {
                var query = db.GetCollection("items").Query().Where("$.tags[*] ANY = @0", tag);
                RequireIndex(query.GetPlan(), "tags");
                lines.Add("tag:" + tag + "=" + Ids(query.ToArray()));
            }
            foreach (var id in db.FileStorage.FindAll().Select(x => x.Id).ToArray().OrderBy(x => x, StringComparer.Ordinal))
            {
                using (var content = new MemoryStream())
                {
                    db.FileStorage.Download(id, content);
                    lines.Add("file:" + id + "=" + Convert.ToBase64String(content.ToArray()));
                }
            }
            return lines.ToArray();
        }

        internal static BsonDocument Item(int id, string state) => new BsonDocument
        {
            ["_id"] = id,
            ["code"] = state + "-" + id.ToString("000"),
            ["name"] = (id % 2 == 0 ? "NAME " : "name ") + (id % 7) + " " + state,
            ["tags"] = new BsonArray { "tag" + id % 3, state },
            ["group"] = id % 5,
            ["price"] = id * 1.5m,
            // In June: LiteDB reads local times, and an hour that a time zone repeats in autumn is ambiguous.
            ["at"] = new DateTime(2020, 6, 10, 0, 0, 0, DateTimeKind.Utc).AddHours(id),
            // 11 gives a document over several pages, which only exists in the log.
            ["pad"] = new string('x', state == "updated" && id == 11 ? 20000 : id * 10)
        };

        private static BsonDocument Fresh(int id) => new BsonDocument { ["_id"] = id, ["key"] = "k" + id.ToString("00") };

        private static readonly string[] TagValues = { "base", "log", "tag0", "tag1", "tag2", "uncommitted", "updated" };

        private static byte[] Bytes(string id, int length) => Enumerable.Range(0, length).Select(x => (byte)(x / 64 + id.Length)).ToArray();

        private static void Upload(LiteDatabase db, string id, int length)
        {
            using (var content = new MemoryStream(Bytes(id, length))) db.FileStorage.Upload(id, id + ".bin", content);
        }

        private static string Ids(IEnumerable<BsonDocument> documents) =>
            string.Join(",", documents.Select(x => x["_id"].AsInt32).OrderBy(x => x));

        private static string Walk(string collection, string index, IEnumerable<BsonDocument> documents, Func<BsonDocument, string[]> keys) =>
            "walk:" + collection + "/" + index + "=" + string.Join(",", documents.SelectMany(x => keys(x).Select(key => new { key, id = x["_id"].AsInt32 }))
                .GroupBy(x => x.key).OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => string.Join("+", x.Select(y => y.id).OrderBy(id => id))));

        // Documents with the same key come in no fixed order, so they are grouped as Walk does.
        private static string Indexed(LiteDatabase db, string collection, string index, string expression)
        {
            var query = db.GetCollection(collection).Query().OrderBy(expression);
            RequireIndex(query.GetPlan(), index);
            var groups = new List<KeyValuePair<BsonValue, List<int>>>();
            foreach (var document in query.ToArray())
            {
                var key = BsonExpression.Create(expression).ExecuteScalar(document);
                if (groups.Count == 0 || groups[groups.Count - 1].Key != key)
                    groups.Add(new KeyValuePair<BsonValue, List<int>>(key, new List<int>()));
                groups[groups.Count - 1].Value.Add(document["_id"].AsInt32);
            }
            return "walk:" + collection + "/" + index + "=" + string.Join(",", groups.Select(x => string.Join("+", x.Value.OrderBy(id => id))));
        }

        private static void RequireIndex(BsonDocument plan, string index)
        {
            if (plan["index"]["name"].AsString != index)
                throw new InvalidOperationException("Expected index " + index + " in the plan " + JsonSerializer.Serialize(plan));
        }
    }
}
