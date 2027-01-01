using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using LiteDB;

// Regenerates the entry of VectorKeys_6_0_0_prerelease_355.zip (LiteDB-Artifacts compatibility/fixtures, pinned by
// LiteDB.Tests/Resources/artifacts.json) with the published 6.0.0-prerelease.355 package:
//   dotnet run --project tools/VectorKeysFixture -- <empty-output-directory>
// That package could write a vector as a key of an ordinary index, but not read it again. An index it wrote therefore
// holds one vector at most; inside documents and arrays it could read vectors, and sorted them after MaxValue.
// The collation is ordinal, because a file with a culture's order opens only where the runtime sorts the same way.
// Index node levels are random and the header holds the creation time, so the hash differs from run to run.
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("usage: VectorKeysFixture <empty-output-directory>");
            return 2;
        }
        var directory = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(directory);
        if (Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Console.Error.WriteLine("output directory is not empty: " + directory);
            return 2;
        }
        LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();

        var file = Path.Combine(directory, "keys.db");
        using (var db = new LiteDatabase(new ConnectionString { Filename = file, Collation = new Collation(127, CompareOptions.Ordinal) }))
        {
            var ids = db.GetCollection("ids");
            for (var i = 1; i <= 5; i++) ids.Insert(new BsonDocument { ["_id"] = i, ["n"] = i });
            ids.Insert(new BsonDocument { ["_id"] = Vector(1, 2), ["n"] = 6 });

            var top = db.GetCollection("top");
            top.EnsureIndex("ix", "$.Vec");
            top.Insert(Row(1, 1));
            top.Insert(Row(2, "text"));
            top.Insert(Row(3, Vector(1, 2)));

            var nested = db.GetCollection("nested");
            nested.EnsureIndex("ix", "$.Vec");
            for (var i = 0; i < 60; i++) nested.Insert(Row(i + 1, Wrap(i * 7 % 60)));
        }

        using (var stream = File.OpenRead(file))
            Console.WriteLine($"{Path.GetFileName(file)} {stream.Length} sha256={Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()}");
        return 0;
    }

    private static BsonValue Wrap(int i)
    {
        BsonValue value = (i / 3 % 5) switch
        {
            0 => BsonValue.MaxValue,
            1 => Vector(i, 1),
            2 => i,
            3 => "text " + i,
            _ => Vector(-i)
        };
        return (i % 3) switch
        {
            0 => new BsonDocument { ["v"] = value },
            1 => new BsonArray(value),
            _ => new BsonDocument { ["v"] = new BsonArray(value) }
        };
    }

    private static BsonValue Vector(params float[] values) => new BsonVector(values);

    private static BsonDocument Row(int id, BsonValue value) => new BsonDocument { ["_id"] = id, ["Vec"] = value };
}
