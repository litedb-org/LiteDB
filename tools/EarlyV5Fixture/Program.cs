using System;
using System.Globalization;
using System.Linq;
using LiteDB;

// Writes the entries of EarlyV5Files.zip (LiteDB.Tests/Resources/artifacts.json) with released packages that stored
// LIMIT_SIZE in the header bytes 92..95, where the current engine keeps its collation stamp. Early v5 packages do not
// write healthy indexes on .NET 8, so run this on .NET Core 3.1. From the repository root:
//   dotnet run --project tools/EarlyV5Fixture -p:LiteDbVersion=5.0.0 -- v500.db write
//   dotnet run --project tools/EarlyV5Fixture -p:LiteDbVersion=5.0.5 -- limit.db write limit
//   dotnet run --project tools/EarlyV5Fixture -p:LiteDbVersion=5.0.5 -- encrypted.db write limit secret
//   dotnet run --project tools/EarlyV5Fixture -p:LiteDbVersion=5.0.4 -- wal.db write limit,log
//   dotnet run --project tools/EarlyV5Fixture -p:LiteDbVersion=5.0.5 -- continued.db write limit
//   dotnet run --project tools/EarlyV5Fixture -p:LiteDbVersion=5.0.21 -- continued.db continue
// behind-end.db is the exception: 5.0.0 on .NET 8 (-p:WriterFramework=net8.0), which links entries behind the index end:
//   dotnet run --project tools/EarlyV5Fixture -p:WriterFramework=net8.0 -p:LiteDbVersion=5.0.0 -- behind-end.db write
// Collection "rows": _id 1..40, name "row<id>", n 41 - _id, a unique index on n, one on name and a computed one,
// UPPER(name). "limit" sets LIMIT_SIZE to 100 MiB, "log" leaves everything but an empty data file in the log.
// "continue" adds _id 41..60 and sets USER_VERSION to 21.
internal static class Program
{
    private static void Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var options = args.Length > 2 ? args[2].Split(',') : new string[0];
        var settings = new ConnectionString { Filename = args[0], Password = args.Length > 3 ? args[3] : null };

        using (var db = new LiteDatabase(settings))
        {
            var rows = db.GetCollection("rows");
            if (args[1] == "continue")
            {
                rows.Insert(Enumerable.Range(41, 20).Select(Row));
                db.Execute("PRAGMA USER_VERSION = 21").Dispose();
            }
            else
            {
                if (options.Contains("log")) db.Execute("PRAGMA CHECKPOINT = 0").Dispose();
                if (options.Contains("limit")) db.Execute("PRAGMA LIMIT_SIZE = 104857600").Dispose();
                rows.EnsureIndex("n", "$.n", true);
                rows.EnsureIndex("name", "$.name", false);
                rows.EnsureIndex("upper", "UPPER($.name)", false);
                rows.Insert(Enumerable.Range(1, 40).Select(Row));
            }
        }

        Console.WriteLine(args[0] + " written by LiteDB " + typeof(LiteDatabase).Assembly.GetName().Version);
    }

    private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["name"] = "row" + id, ["n"] = 41 - id };
}
