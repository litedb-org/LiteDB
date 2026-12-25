using System.Diagnostics;
using System.IO.Compression;
using LiteDB.Engine;

namespace LiteDB.Fuzz.Targets;

/// <summary>
/// The first write to a database of LiteDB 5.0.21 whose log is not empty, next to a result that is still
/// open on a read-only Shared connection. The write converts the file and replaces the log that the result
/// reads, so it has to wait. It is held to the documented contract: it changes nothing while it waits, it
/// is refused only when the result stayed open for about a second, a refused write can be repeated, and
/// neither side loses or invents a row.
/// It draws from its own generator, so the recorded inputs of the target that runs it stay valid.
/// </summary>
internal static class ConversionWaitScenario
{
    private const string Archive = "LegacyWalLarge_5_0_21.zip";
    private const int Rows = 400;
    // A refusal needs the last look at the readers about a second after the first one.
    private static readonly TimeSpan CertainlyInTime = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private enum Ending { ReadOn, Abandon, ReadInside, StayOpen }

    /// <summary>All eight combinations of protocol and ending first, then an occasional repetition.</summary>
    internal static bool Due(FuzzContext context) => context.Steps <= 8 || context.Steps % 16 == 0;

    internal static void Run(FuzzContext context)
    {
        var random = new Random(unchecked(context.Seed * 397 ^ context.Steps));
        var combination = context.Steps <= 8 ? context.Steps - 1 : random.Next(8);
        var twoFile = combination % 2 == 1;
        var ending = (Ending)(combination / 2);
        var encrypted = random.Next(2) == 0;
        var password = encrypted ? "wal-secret" : null;
        var about = $"{(twoFile ? "two-file" : "default Shared")}, {ending}, {(encrypted ? "encrypted" : "plain")}";

        var directory = Directory.CreateDirectory(Path.Combine(context.DirectoryPath, $"conversion-{context.Steps}")).FullName;
        var file = context.RegisterFile(Path.Combine(directory, "legacy.db"));
        var log = Path.Combine(directory, "legacy-log.db");
        Extract(encrypted ? "encrypted" : "plain", file, log);
        var original = Bytes(file, log);
        var model = new SortedDictionary<int, int>(Enumerable.Range(1, Rows).ToDictionary(id => id, id => 7 * id));
        var added = Enumerable.Range(1, random.Next(1, 30)).ToArray();

        using (var reading = new LiteDatabase(Connection(file, password, twoFile, readOnly: true)))
        {
            using var met = new ManualResetEventSlim();
            // The writer's second starts at its first look, whenever this thread wakes up.
            var firstLook = 0L;
            using var writing = new LiteDatabase(Connection(file, password, twoFile, readOnly: false).CreateEngine(settings =>
                settings.CheckpointStage = stage =>
                {
                    if (stage != "conversion-wait") return;
                    Interlocked.CompareExchange(ref firstLook, Stopwatch.GetTimestamp(), 0);
                    met.Set();
                }));
            Exception failure;
            TimeSpan open;
            using (var result = reading.GetCollection("rows").FindAll().GetEnumerator())
            {
                var seen = 0;
                for (var rows = random.Next(1, Rows - 1); rows > 0; rows--) Next();
                Exception thrown = null;
                var writer = new Thread(() =>
                {
                    try { Insert(); }
                    catch (Exception error) { thrown = error; }
                }) { IsBackground = true };
                writer.Start();
                context.Check(met.Wait(Limit), $"The first write did not wait for the open result ({about}): {thrown}");
                context.Check(original.SequenceEqual(Bytes(file, log)), $"A waiting write changed the file ({about}).");

                if (ending == Ending.StayOpen) Join();
                if (ending != Ending.Abandon)
                {
                    while (seen < Rows)
                    {
                        Next();
                        // Needs the mutex that the waiting write uses, and the result cannot end without it.
                        if (ending == Ending.ReadInside && seen % 40 == 0) Check(reading.GetCollection("rows").FindById(seen), seen);
                    }
                    context.Check(!result.MoveNext(), $"The open result returned more rows than it started from ({about}).");
                }
                result.Dispose();
                open = Stopwatch.GetElapsedTime(Interlocked.Read(ref firstLook));
                Join();
                failure = thrown;

                void Next()
                {
                    context.Check(result.MoveNext(), $"The open result ended after {seen} rows ({about}).");
                    Check(result.Current, ++seen);
                }

                void Join() => context.Check(writer.Join(Limit), $"The first write neither ended nor was refused ({about}).");
            }

            if (ending == Ending.StayOpen || failure != null)
            {
                context.Check(failure is LiteException { ErrorCode: LiteException.LOCK_TIMEOUT },
                    $"A write next to a result that stays open ended with {failure?.ToString() ?? "success"} ({about}).");
                context.Check(ending == Ending.StayOpen || open > CertainlyInTime,
                    $"The write was refused although the result was open for only {open.TotalMilliseconds:F0} ms ({about}).");
                context.Check(original.SequenceEqual(Bytes(file, log)), $"A refused write changed the file ({about}).");
                Insert();
            }

            context.Check(!original.SequenceEqual(Bytes(file, log)), $"The write left the file unconverted ({about}).");
            var target = writing.GetCollection("rows");
            for (var change = random.Next(1, 12); change > 0; change--)
            {
                var id = random.Next(1, Rows + 1);
                if (random.Next(3) == 0) context.Check(target.Delete(id) == model.Remove(id), $"Delete disagrees with the model ({about}).");
                else target.Upsert(Document(id, model[id] = random.Next()));
            }
            Verify(reading);
            Verify(writing);

            void Insert() => writing.GetCollection("other").Insert(added.Select(id => new BsonDocument { ["_id"] = id }));
        }

        LiteDatabase.ReleaseIdle(file);
        using (var reopened = new LiteDatabase(new ConnectionString { Filename = file, Password = password }))
        {
            Verify(reopened);
            reopened.Checkpoint();
        }
        DatabaseIntegrityVerifier.Verify(context, file, password);
        context.Metrics["conversionWaits"] = context.Metrics.TryGetValue("conversionWaits", out var count) ? (int)count + 1 : 1;
        // Passed: these files are no evidence any more. A failed step keeps them.
        context.Files.Remove(file);
        try { Directory.Delete(directory, true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        void Check(BsonDocument row, int id) => context.Check(row != null &&
            ChecksumFixture.Equal(row, Document(id, 7 * id)), $"Row {id} of the 5.0.21 file was read as {row} ({about}).");

        void Verify(LiteDatabase db)
        {
            var rows = db.GetCollection("rows").Query().OrderBy("_id").ToArray();
            context.Check(rows.Length == model.Count && rows.Zip(model, (row, expected) =>
                ChecksumFixture.Equal(row, Document(expected.Key, expected.Value))).All(equal => equal),
                $"The converted rows differ from the model ({about}).");
            context.Check(db.GetCollection("other").Query().OrderBy("_id").ToArray().Select(row => row["_id"].AsInt32).SequenceEqual(added),
                $"The documents of the first write differ from the model ({about}).");
        }
    }

    private static BsonDocument Document(int id, int value) =>
        new() { ["_id"] = id, ["value"] = value, ["pad"] = new string('x', 1000) };

    // Default Shared, which is one-file where the platform has it, or two-file on request.
    private static ConnectionString Connection(string file, string password, bool twoFile, bool readOnly)
    {
        var connection = new ConnectionString { Filename = file, Password = password, ReadOnly = readOnly, Connection = ConnectionType.Shared };
        if (twoFile) connection.SharedOneFile = false;
        return connection;
    }

    private static void Extract(string name, string file, string log)
    {
        using var zip = ZipFile.OpenRead(Path.Combine(AppContext.BaseDirectory, "Corpus", "Legacy", Archive));
        zip.GetEntry(name + ".db").ExtractToFile(file);
        zip.GetEntry(name + "-log.db").ExtractToFile(log);
    }

    private static byte[] Bytes(params string[] files) => files.SelectMany(file =>
    {
        if (!File.Exists(file)) return Array.Empty<byte>();
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }).ToArray();
}
