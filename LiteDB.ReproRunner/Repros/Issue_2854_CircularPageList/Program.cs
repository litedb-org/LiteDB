using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_2854_CircularPageList;

/// <summary>
/// Repro of LiteDB issue #2854: the list of data pages with free space leads back to its first page.
/// Exit code 0 means the bug reproduced, 1 that it is fixed, 2 that the repro proves nothing.
/// </summary>
internal static class Program
{
    private const int PageSize = 8192;
    private const int Rows = 60;

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        // A development prerelease build refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
        var context = ReproContext.FromEnvironment();
        var directory = Path.Combine(context.SharedDatabaseRoot ?? Path.GetTempPath(), "Issue_2854_CircularPageList-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(host, Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "The bug reproduced." : "The bug did not reproduce.");
            return reproduced ? 0 : 10;
        }
        catch (Exception error)
        {
            host.SendResult(false, "INCONCLUSIVE: " + error.Message, new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 2;
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static bool Reproduce(ReproHostClient host, string path)
    {
        using (var db = new LiteDatabase($"filename={path};compact storage=legacy"))
        {
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("name", "$.name");
            for (var id = 1; id <= Rows; id++)
            {
                rows.Insert(new BsonDocument { ["_id"] = id, ["name"] = "name-" + id.ToString("D3"), ["payload"] = new string('p', 1000) });
            }
            db.Checkpoint();
        }

        var bytes = File.ReadAllBytes(path);
        MakeLegacy(bytes);
        Damage(bytes);
        File.WriteAllBytes(path, bytes);

        // 999 is the only error that marks the file, so that AutoRebuild repairs it in the next open
        var error = Use(path, autoRebuild: false);
        Require(error != null, "the damage was not noticed");
        host.SendLog($"Damaged file: {error!.GetType().Name}: {error.Message}");
        var recovery = Use(path, autoRebuild: true);
        host.SendLog($"With AutoRebuild: {recovery?.Message ?? "recovered"}");

        if (error is LiteException { ErrorCode: 999 })
        {
            Require(recovery == null, "the reported damage was not repaired: " + recovery);
            return false;
        }

        Require(error is not LiteException && recovery != null, "neither the old nor the new behavior: " + error);
        return true;
    }

    private static Exception? Use(string path, bool autoRebuild)
    {
        try
        {
            using var db = new LiteDatabase($"filename={path};auto-rebuild={autoRebuild}");
            Require(db.GetCollection("rows").FindAll().Count() == Rows, "a document is missing");
            Require(db.DropCollection("rows"), "the collection was not dropped");
            return null;
        }
        catch (Exception error) when (error is not InvalidOperationException)
        {
            return error;
        }
    }

    /// <summary>Give a file of a newer engine the page format of 5.x, which has no checksums.</summary>
    private static void MakeLegacy(byte[] bytes)
    {
        const int pageFormat = 31, fileVersion = 59, newerFields = 109, fieldsEnd = 191;
        if (bytes[fileVersion] == 8) return;
        bytes[fileVersion] = 8;
        Array.Clear(bytes, newerFields, fieldsEnd - newerFields);
        for (var page = 0; page < bytes.Length; page += PageSize) bytes[page + pageFormat] = 0;
    }

    /// <summary>Link the data pages of the collection in a circle.</summary>
    private static void Damage(byte[] bytes)
    {
        const int pageType = 4, nextPageID = 9, freeDataPages = 32, collectionPage = 2, dataPage = 4;
        int[] Pages(int type) => Enumerable.Range(1, bytes.Length / PageSize - 1).Where(x => bytes[x * PageSize + pageType] == type).ToArray();
        void Link(int position, int page) => BitConverter.GetBytes(page).CopyTo(bytes, position);

        var pages = Pages(dataPage);
        Require(pages.Length > 2, "the collection needs several data pages");
        for (var i = 0; i < pages.Length; i++) Link(pages[i] * PageSize + nextPageID, pages[(i + 1) % pages.Length]);
        Link(Pages(collectionPage).Single() * PageSize + freeDataPages, pages[0]);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
