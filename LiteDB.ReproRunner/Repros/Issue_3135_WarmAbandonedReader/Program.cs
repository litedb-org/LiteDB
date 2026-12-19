using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3135_WarmAbandonedReader;

/// <summary>
/// A streamed Shared result served from the connection's cached (warm) snapshot is
/// abandoned: enumerated partially, never disposed, then collected. The known-bad dev
/// commit never releases its reader lease, so every later Rebuild on the file is refused
/// as long as the process lives (exit 0). The fix releases it after the collection (exit 1).
/// Any other outcome exits 2.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = ShortDirectory(context.SharedDatabaseRoot);
        Directory.CreateDirectory(directory);

        try
        {
            var path = Path.Combine(directory, "r.db");
            // Windows disables Shared coordination, and with it the cached snapshot, for a
            // database path over 239 characters. Never let a long root change the tested path.
            var outcome = OperatingSystem.IsWindows() && path.Length > CoordinationPathLimit
                ? $"INCONCLUSIVE: database path has {path.Length} characters, over the {CoordinationPathLimit}-character Windows coordination limit: {path}"
                : Reproduce(path);
            Console.WriteLine(outcome);
            var reproduced = outcome.StartsWith("REPRODUCED", StringComparison.Ordinal);
            host.SendResult(reproduced, outcome);
            return reproduced ? 0 : outcome.StartsWith("FIXED", StringComparison.Ordinal) ? 1 : 2;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 2;
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private const int CoordinationPathLimit = 239;

    /// <summary>
    /// The runner's own root nests the repro name and a GUID twice, which puts the database
    /// near 270 characters on a Windows CI checkout. Use it only while the result stays short;
    /// otherwise use a short directory under the temporary root.
    /// </summary>
    private static string ShortDirectory(string? runnerRoot)
    {
        var name = "lr3135-" + Guid.NewGuid().ToString("N").Substring(0, 12);
        if (runnerRoot != null && Path.Combine(runnerRoot, name, "r.db").Length <= 160) return Path.Combine(runnerRoot, name);
        return Path.Combine(Path.GetTempPath(), name);
    }

    /// <summary>
    /// The cached snapshot under test belongs to the lease-file Shared protocol. Builds whose
    /// default is one-file coordination select it only with "shared one file=false"; the
    /// known-bad package has no such key and ignores it, as it ignores any unknown key.
    /// The connection-string form compiles against both.
    /// </summary>
    private static ConnectionString LeaseFileShared(string path) =>
        new ConnectionString("connection=shared;shared one file=false") { Filename = path };

    private static string Reproduce(string path)
    {
        // 160 rows of 1 KB exceed the buffering budget, so a full scan streams.
        using (var seed = new LiteDatabase(path))
            seed.GetCollection("docs").Insert(Enumerable.Range(1, 160)
                .Select(id => new BsonDocument { ["_id"] = id, ["payload"] = new string('x', 1024) }));

        using var db = new LiteDatabase(LeaseFileShared(path));
        var docs = db.GetCollection("docs");
        // Control: with no abandoned result, nothing refuses a rebuild.
        db.Rebuild();
        // Consecutive reads install the connection's cached snapshot; the next query streams from it.
        for (var i = 0; i < 4; i++)
            if (docs.FindById(1) == null) return "UNEXPECTED: seeded row missing";
        if (!AbandonFromCachedSnapshot(path, docs))
            return "INCONCLUSIVE: the stream waited for the database mutex, so it did not come from the cached snapshot " +
                "(cached reads need a volume that supports the coordination page, not overlayfs or tmpfs, " +
                $"LITEDB_DISABLE_SHARED_MAPPED_READS unset and on Windows a path of at most 239 characters): {path}";

        var watch = Stopwatch.StartNew();
        string refusal = null;
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            try
            {
                db.Rebuild();
                return $"FIXED: the abandoned warm result released its reader lease after {watch.ElapsedMilliseconds} ms";
            }
            catch (LiteException error) when (error.Message.Contains("Close shared readers"))
            {
                refusal = error.Message;
            }
            Thread.Sleep(100);
        }
        return refusal == null
            ? "UNEXPECTED: no outcome"
            : $"REPRODUCED: rebuild still refused 10 s after the abandoned warm result was collected: {refusal}";
    }

    /// <summary>
    /// Abandons the stream while another connection holds the database mutex in an open
    /// write transaction. Every uncached read path waits for that mutex; only a read from
    /// the cached snapshot completes, so completion proves which path the stream took.
    /// </summary>
    private static bool AbandonFromCachedSnapshot(string path, ILiteCollection<BsonDocument> docs)
    {
        using var peer = new LiteDatabase(LeaseFileShared(path));
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Exception peerError = null;
        var holder = new Thread(() =>
        {
            try
            {
                peer.BeginTrans();
                peer.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 });
                held.Set();
                release.Wait();
                peer.Rollback();
            }
            catch (Exception error) { peerError = error; held.Set(); }
        }) { IsBackground = true };
        holder.Start();
        if (!held.Wait(TimeSpan.FromSeconds(30)) || peerError != null)
            throw new InvalidOperationException("The peer could not hold the database mutex.", peerError);
        Exception scanError = null;
        var abandoner = new Thread(() =>
        {
            try { Abandon(docs); }
            catch (Exception error) { scanError = error; }
        }) { IsBackground = true };
        abandoner.Start();
        var cached = abandoner.Join(TimeSpan.FromSeconds(5));
        release.Set();
        if (!holder.Join(TimeSpan.FromSeconds(30)) || peerError != null)
            throw new InvalidOperationException("The peer could not end its transaction.", peerError);
        if (!abandoner.Join(TimeSpan.FromSeconds(30)) || scanError != null)
            throw new InvalidOperationException("The scan did not finish.", scanError);
        return cached;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Abandon(ILiteCollection<BsonDocument> docs)
    {
        var rows = docs.FindAll().GetEnumerator();
        if (!rows.MoveNext()) throw new InvalidOperationException("The scan returned no row.");
    }
}
