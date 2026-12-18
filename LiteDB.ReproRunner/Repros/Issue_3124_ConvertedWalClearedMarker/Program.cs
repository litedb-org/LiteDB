using System.IO.Compression;
using System.Reflection;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3124_ConvertedWalClearedMarker;

// Black-box reproduction: legacy 5.0.21 v8 data beside its own converted WAL whose first page
// lost its format marker, in two shapes. A: the first frame keeps a valid trailer, re-salted so
// that legacy slot 1 reads as an unconfirmed Data page (CRC low byte = page type, salt byte =
// confirmed flag), a state a real conversion draws for about one salt in 10923. B: the first
// trailer is cut after its magic and position, which legacy replay discards as a torn slot.
// Deliberately mismatched pairs (corrupt-input evidence), not a synced-crash claim.
internal static class Program
{
    private const int PageSize = 8192;
    private const int MetadataSize = 64;

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var directory = Path.Combine(ReproContext.FromEnvironment().SharedDatabaseRoot ?? Path.GetTempPath(),
            "fwalmark-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var engine = typeof(LiteDatabase).Assembly;
        host.SendLog($"LiteDB {engine.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion} loaded from {engine.Location}");
        engine.GetType("LiteDB.LiteDBPragmas")?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
        try
        {
            var code = Run(directory, host);
            host.SendResult(code == 0, code == 0
                ? "REPRODUCED: legacy data opened beside both converted WALs whose first format marker was cleared."
                : "FIXED: both converted WALs were refused twice and both files were preserved.");
            return code;
        }
        catch (Exception error)
        {
            host.SendResult(false, "INCONCLUSIVE: " + error, new { Exception = error.ToString() });
            return 2;
        }
        finally { Directory.Delete(directory, true); }
    }

    // Exit 0: both mismatched pairs opened (known bad). Exit 1: both refused twice with both
    // files unchanged (fixed). Anything mixed is inconclusive.
    private static int Run(string directory, ReproHostClient host)
    {
        var path = Path.Combine(directory, "repro.db");
        var log = Path.Combine(directory, "repro-log.db");
        var legacy = Fixture();
        Require(legacy[59] == 8, "Expected authentic v8 fixture");
        File.WriteAllBytes(path, legacy);
        byte[] wal;
        using (var db = new LiteDatabase(path))
        {
            db.CheckpointSize = 0;
            db.Checkpoint();
            var rows = db.GetCollection("rows");
            rows.Update(rows.FindAll().First());
            wal = ReadShared(log);
        }
        Require(wal.Length >= PageSize + MetadataSize && BitConverter.ToUInt32(wal, 0) == 3 && wal[18] == 1 && wal[31] == 0xA5 &&
            BitConverter.ToUInt32(wal, PageSize) == 0x314C4157 && BitConverter.ToInt64(wal, PageSize + 24) == 0,
            "Expected one confirmed modern page 3 with its first trailer");
        Require(FrameCrc(wal) == BitConverter.ToUInt32(wal, PageSize + 4), "Local CRC-32C does not match the frame");

        // A: the whole first frame, re-salted so its trailer passes legacy slot checks.
        var resalted = (byte[])wal.Clone();
        Resalt(resalted);
        Require(resalted[PageSize + 4] == 4 && resalted[PageSize + 18] == 0 && FrameCrc(resalted) == BitConverter.ToUInt32(resalted, PageSize + 4),
            "Re-salted frame is not valid by its own trailer");
        resalted[31] = 0;
        // B: the conversion's own salt, its first trailer cut after magic and position (32 bytes).
        var truncated = wal.Take(PageSize + 32).ToArray();
        truncated[31] = 0;

        var opened = 0;
        var refused = 0;
        foreach (var (name, bytes) in new[] { ("resalted", resalted), ("truncated-trailer", truncated) })
        {
            File.WriteAllBytes(path, legacy);
            File.WriteAllBytes(log, bytes);
            var outcome = Open(path, log, legacy, bytes, name, host);
            if (outcome == 0) opened++;
            else refused++;
        }
        if (opened == 2) return 0;
        Require(refused == 2, $"Mixed outcome: {opened} opened, {refused} refused");
        return 1;
    }

    // 0: the first open succeeded. 1: both opens refused and both files are unchanged.
    private static int Open(string path, string log, byte[] legacy, byte[] wal, string name, ReproHostClient host)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            LiteException? failure = null;
            try { using var db = new LiteDatabase(path); _ = db.GetCollection("rows").Count(); }
            catch (LiteException error) { failure = error; }
            var dataSame = File.ReadAllBytes(path).SequenceEqual(legacy);
            var logSame = File.Exists(log) && File.ReadAllBytes(log).SequenceEqual(wal);
            host.SendLog($"{name} attempt={attempt + 1} dataSame={dataSame} logSame={logSame} error={failure}");
            if (failure == null)
            {
                Require(attempt == 0, $"{name}: refused once, then opened");
                return 0;
            }
            Require(failure.ErrorCode == LiteException.INVALID_DATABASE && failure.Message.Contains("converted database") &&
                dataSame && logSame, $"{name}: unexpected refusal or mutation");
        }
        return 1;
    }

    // Deterministic salt with the confirmed byte (P_IS_CONFIRMED, trailer byte 18) clear, then
    // the first salt bytes searched until the CRC's low byte (P_PAGE_TYPE) is Data (4).
    private static void Resalt(byte[] wal)
    {
        for (var i = 0; i < 16; i++) wal[PageSize + 8 + i] = (byte)(0x5A + i);
        wal[PageSize + 18] = 0;
        for (var candidate = 0; candidate < 0x10000; candidate++)
        {
            wal[PageSize + 8] = (byte)candidate;
            wal[PageSize + 9] = (byte)(candidate >> 8);
            BitConverter.GetBytes(FrameCrc(wal)).CopyTo(wal, PageSize + 4);
            if (wal[PageSize + 4] == 4) return;
        }
    }

    // CRC-32C over the page and its metadata with the CRC field read as zero (WalChecksum.IsFrame).
    private static uint FrameCrc(byte[] wal)
    {
        var frame = wal.Take(PageSize + MetadataSize).ToArray();
        Array.Clear(frame, PageSize + 4, 4);
        var crc = uint.MaxValue;
        foreach (var b in frame)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x82F63B78u : crc >> 1;
        }
        return ~crc;
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static byte[] Fixture()
    {
        using var resource = typeof(Program).Assembly.GetManifestResourceStream("IndexMigration_5_0_21.zip")!;
        using var zip = new ZipArchive(resource, ZipArchiveMode.Read);
        using var input = zip.GetEntry("plain.db")!.Open();
        using var bytes = new MemoryStream();
        input.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
