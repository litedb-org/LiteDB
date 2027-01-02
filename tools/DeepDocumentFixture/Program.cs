using System;
using System.Globalization;
using System.Threading;
using LiteDB;

// Writes one entry of DeepDocuments.zip (LiteDB.Tests/Resources/artifacts.json, issue #2981) with a released
// package that had no nesting limit. Run from the repository root:
//   dotnet run --project tools/DeepDocumentFixture -p:LiteDbVersion=5.0.21 -- v5.db
//   dotnet run --project tools/DeepDocumentFixture -p:LiteDbVersion=5.0.21 -- v5-encrypted.db secret
//   dotnet run --project tools/DeepDocumentFixture -p:LiteDbVersion=4.1.4 -- v4.db
//   dotnet run --project tools/DeepDocumentFixture -p:LiteDbVersion=5.0.21 -- v5-stale-key.db
//   dotnet run --project tools/DeepDocumentFixture -p:LiteDbVersion=6.0.0-prerelease.114 -- v6-prerelease-vector.db
// Collection "rows": _id 1..20 are flat except the ones below. Index "name" is a member path, index "upper" is
// computed. The double key 5.5 makes the index migration read its document.
// v5-stale-key.db holds one deep row whose Double price became a Decimal: 5.0.21 left the old key in the index, so
// the migration reads and repairs the document. v6-prerelease-vector.db holds two rows, one deep, with a vector index on
// a computed expression, which the migration evaluates on each document.
internal static class Program
{
    private static void Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        // The writer recurses once per level.
        var thread = new Thread(() => Write(args[0], args.Length > 1 ? args[1] : null), 16 * 1024 * 1024);
        thread.Start();
        thread.Join();
    }

    private static void Write(string filename, string password)
    {
        using (var db = new LiteDatabase(new ConnectionString { Filename = filename, Password = password }))
        {
            var rows = db.GetCollection("rows");
            if (filename.EndsWith("v5-stale-key.db"))
            {
                rows.EnsureIndex("price", "$.price", false);
                var row = new BsonDocument { ["_id"] = 1, ["price"] = 19.99, ["Value"] = Nest(300, _ => false) };
                rows.Insert(row);
                row["price"] = 19.99m;
                rows.Update(row);
                return;
            }
#if VECTOR_INDEX
            LiteDB.Vector.LiteCollectionVectorExtensions.EnsureIndex(rows, "vec", BsonExpression.Create("IIF($.flip, $.a, $.b)"),
                new LiteDB.Vector.VectorIndexOptions(2));
            for (var id = 1; id <= 2; id++)
            {
                rows.Insert(new BsonDocument
                {
                    ["_id"] = id, ["flip"] = id == 1, ["a"] = new BsonVector(new[] { 1f, 0f }), ["b"] = new BsonVector(new[] { 0f, 1f }),
                    ["Value"] = id == 2 ? Nest(300, _ => false) : BsonValue.Null
                });
            }
#else

            rows.EnsureIndex("name", "$.name", false);
            rows.EnsureIndex("upper", "UPPER($.name)", false);

            for (var id = 1; id <= 20; id++)
            {
                var row = new BsonDocument { ["_id"] = id == 5 ? new BsonValue(5.5) : id, ["name"] = "row" + id };
                if (id == 2) row["Value"] = Nest(300, _ => false);
                if (id == 3) row["Value"] = Nest(300, _ => true);
                if (id == 4) row["Value"] = Nest(2000, level => level % 2 == 0);
                if (id == 5) row["Value"] = Nest(300, _ => false);
                rows.Insert(row);
            }
#endif
        }

        Console.WriteLine(filename + " written by LiteDB " + typeof(LiteDatabase).Assembly.GetName().Version);
    }

    private static BsonValue Nest(int wrappers, Func<int, bool> array)
    {
        BsonValue value = new BsonDocument { ["leaf"] = true };

        for (var level = 0; level < wrappers; level++)
        {
            value = array(level) ? (BsonValue)new BsonArray { value } : new BsonDocument { ["next"] = value };
        }

        return value;
    }
}
