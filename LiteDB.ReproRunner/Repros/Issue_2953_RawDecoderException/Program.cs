using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_2953_RawDecoderException;

/// <summary>
/// Repro of LiteDB issue #2953: an unknown type byte in one index key.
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
        var directory = Path.Combine(context.SharedDatabaseRoot ?? Path.GetTempPath(), "Issue_2953_RawDecoderException-" + Guid.NewGuid().ToString("N"));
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
            Require(db.GetCollection("rows").Find("$.name >= 'name-'").Count() == Rows, "an index entry is missing");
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

    /// <summary>Damage the type byte of one key in the index on "name".</summary>
    private static void Damage(byte[] bytes)
    {
        const int pageType = 4, indexPage = 3, stringKey = 6;
        var text = System.Text.Encoding.UTF8.GetBytes("name-023");
        for (var page = 0; page < bytes.Length; page += PageSize)
        {
            if (bytes[page + pageType] != indexPage) continue;
            var at = bytes.AsSpan(page, PageSize).IndexOf(text);
            if (at < 0) continue;
            Require(bytes[page + at - 1] == text.Length && bytes[page + at - 2] == stringKey, "this is not an index key");
            bytes[page + at - 2] = 0x3F;
            return;
        }
        throw new InvalidOperationException("The index key was not found.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
