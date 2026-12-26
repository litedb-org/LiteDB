using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using LiteDB;
using LiteDB.Vector;

// Regenerates the entries of VectorFreePages_6_0_0_prerelease_355.zip (LiteDB-Artifacts compatibility/fixtures,
// pinned by LiteDB.Tests/Resources/artifacts.json) with the published 6.0.0-prerelease.355 package:
//   dotnet run --project tools/VectorFreePagesFixture -- <empty-output-directory>
// That package listed vector pages as free that have no space for another node, so the next insert failed with error
// 999. Collection "d<dimensions>" holds { _id: i, v: [0 % (i + 1), 1 % (i + 1), ...] } and the vector index "v".
// The collation is ordinal, because a file with a culture's order opens only where the runtime sorts the same way.
// Node levels are random and the header holds the creation time, so the hashes differ from run to run.
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("usage: VectorFreePagesFixture <empty-output-directory>");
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

        Full(Path.Combine(directory, "ok.db"));
        Failed(Path.Combine(directory, "failed.db"));
        List(Path.Combine(directory, "list.db"));

        foreach (var file in Directory.GetFiles(directory).OrderBy(x => x, StringComparer.Ordinal))
        {
            using var stream = File.OpenRead(file);
            Console.WriteLine($"{Path.GetFileName(file)} {stream.Length} sha256={Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()}");
        }
        return 0;
    }

    /// <summary>As many documents as the package can insert: the page at the head of each free list is too full.</summary>
    private static void Full(string file)
    {
        foreach (var (dimensions, count) in new[] { (512, 3), (768, 2), (1024, 1), (1536, 1) })
        {
            using var db = Open(file);
            var rows = Create(db, dimensions);
            for (var i = 1; i <= count; i++) rows.Insert(Document(i, dimensions));
        }
    }

    /// <summary>
    /// The same documents, and then one more in a database opened again. It fails and marks the file as damaged (header
    /// byte 191), so AutoRebuild rebuilds it. The log file left behind holds nothing that was committed.
    /// </summary>
    private static void Failed(string file)
    {
        Full(file);
        using (var db = Open(file)) ExpectFailure(() => db.GetCollection("d768").Insert(Document(3, 768)));
        File.Delete(Path.ChangeExtension(file, null) + "-log.db");
        if (File.ReadAllBytes(file)[191] != 1) throw new InvalidOperationException("the file is not marked as damaged");
    }

    /// <summary>
    /// Sizes at which full pages have no free byte. A deleted node then leaves its own length, 4 bytes less than another
    /// one needs. Three pages are filled and a fourth begun; documents 1 and perPage + 1 are deleted: two pages that
    /// are too full are listed before the one with space.
    /// </summary>
    private static void List(string file)
    {
        foreach (var (dimensions, perPage) in new[] { (364, 5), (466, 4), (636, 3), (976, 2) })
        {
            using var db = Open(file);
            var rows = Create(db, dimensions);
            for (var i = 1; i <= perPage * 3 + 1; i++) rows.Insert(Document(i, dimensions));
            rows.Delete(1);
            rows.Delete(perPage + 1);
        }
    }

    private static void ExpectFailure(Action action)
    {
        try
        {
            action();
        }
        catch (LiteException error) when (error.ErrorCode == 999)
        {
            Console.WriteLine("expected: " + error.Message);
            return;
        }
        throw new InvalidOperationException("the insert was expected to fail");
    }

    private static LiteDatabase Open(string file) => new LiteDatabase(new ConnectionString
    {
        Filename = file, Collation = new Collation(127, CompareOptions.Ordinal)
    });

    private static ILiteCollection<BsonDocument> Create(LiteDatabase db, int dimensions)
    {
        var rows = db.GetCollection("d" + dimensions);
        rows.EnsureIndex("v", "$.v", new VectorIndexOptions((ushort)dimensions));
        return rows;
    }

    private static BsonDocument Document(int id, int dimensions) => new BsonDocument
    {
        ["_id"] = id, ["v"] = new BsonVector(Enumerable.Range(0, dimensions).Select(i => (float)(i % (id + 1))).ToArray())
    };
}
