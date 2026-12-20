using LiteDB;

namespace Ab5021Benchmarks;

internal sealed class Workload
{
    private readonly string _config;
    private readonly string _root;
    private readonly int _count;
    private readonly int _small;
    private readonly bool _record;
    private readonly Document[] _documents;
    public List<Sample> Samples { get; } = new();

    public Workload(string config, string root, int count, int small, bool record)
    {
        _config = config;
        _root = root;
        _count = count;
        _small = small;
        _record = record;
        Directory.CreateDirectory(root);
        var random = new Random(5021);
        _documents = Enumerable.Range(1, count).Select(id => new Document
        {
            Id = id, Key = id * 17, Value = random.Next(1000),
            Payload = Convert.ToHexString(Enumerable.Range(0, 48).Select(_ => (byte)random.Next(256)).ToArray())
        }).ToArray();
    }

    // Subsets are report-only, enforced by both the orchestrator and evaluator.
    private static readonly HashSet<string>? Selected =
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BENCHMARK_SCENARIOS")) ? null :
        new HashSet<string>(Environment.GetEnvironmentVariable("BENCHMARK_SCENARIOS")!.Split(','));

    public void Run()
    {
        var path = Path.Combine(_root, "main.db");
        using (var db = Open(path))
        {
            VerifyCheckpointMode(db);
            Require(db.CheckpointSize == 1000, "default checkpoint threshold changed");
            var col = db.GetCollection<Document>("documents");
            col.EnsureIndex(x => x.Key, true);
            Measure("bulk_insert_100k", _count, path, () =>
            {
                Require(db.BeginTrans(), "begin bulk");
                Require(col.Insert(_documents) == _count, "bulk count");
                Require(db.Commit(), "commit bulk");
            });
            Verify(col, 0);
            var random = new Random(5021);
            var ids = Enumerable.Range(0, _count / 10).Select(_ => random.Next(1, _count + 1)).ToArray();
            long found = 0;
            Measure("indexed_point_10k", ids.Length, path, () =>
            {
                foreach (var id in ids)
                {
                    var doc = col.FindOne(Query.EQ("Key", id * 17));
                    Require(doc != null && doc.Id == id, "indexed result");
                    found += doc.Id;
                }
            });
            Require(found == ids.Sum(id => (long)id), "point checksum");
            long sum = 0;
            Measure("full_scan_3x100k", 3 * _count, path, () =>
            {
                for (var i = 0; i < 3; i++)
                    foreach (var doc in col.Find(Query.GTE("Value", 0))) sum += doc.Id;
            });
            Require(sum == 3L * _count * (_count + 1) / 2, "scan checksum");
            ReadControls(db, col, path);
            var updates = _documents.Take(_count / 10).Select(d => new Document
            {
                Id = d.Id, Key = d.Key, Value = d.Value + 1000, Payload = d.Payload
            }).ToArray();
            Measure("update_10k_one_tx", updates.Length, path, () =>
            {
                Require(db.BeginTrans(), "begin update");
                Require(col.Update(updates) == updates.Length, "update count");
                Require(db.Commit(), "commit update");
            });
            Require(col.Find(Query.GTE("Value", 1000)).Count() == updates.Length, "updated values");
            Measure("delete_10k_one_tx", _count / 10, path, () =>
            {
                Require(db.BeginTrans(), "begin delete");
                Require(col.DeleteMany(Query.LTE("_id", _count / 10)) == _count / 10, "delete count");
                Require(db.Commit(), "commit delete");
            });
            Verify(col, _count / 10);
            db.Checkpoint();
        }
        Measure("open_close_20x", 20, path, () =>
        {
            for (var i = 0; i < 20; i++)
            {
                using var db = Open(path);
                Require(db.GetCollectionNames().Single() == "documents", "open collection");
            }
        });
        using (var db = Open(path))
        {
            // Untimed: the opens timed above ran the same connection settings.
            VerifyCheckpointMode(db);
            Verify(db.GetCollection<Document>("documents"), _count / 10);
        }
        if (Selected == null || Selected.Contains("single_insert_5k_tx")) SmallTransactions();
        if (Selected == null || Selected.Contains("checkpoint_100k")) Checkpoint();
#if DEV
        if (_config == "dev-default" && Selected == null)
            Samples.AddRange(new DurableWriters(_config, _root, _documents.Take(_small).ToArray(), _record).Run());
#endif
    }

    private void ReadControls(LiteDatabase db, ILiteCollection<Document> col, string path)
    {
        long selective = 0;
        Measure("selective_scan_3x100k", 3 * _count, path, () =>
        {
            for (var i = 0; i < 3; i++)
                foreach (var doc in col.Find(Query.GTE("Value", 990))) selective += doc.Id;
        });
        Require(selective == 3 * _documents.Where(d => d.Value >= 990).Sum(d => (long)d.Id), "selective checksum");

        long count = 0;
        Measure("count_scan_3x100k", 3 * _count, path, () =>
        {
            for (var i = 0; i < 3; i++) count += col.Count(Query.GTE("Value", 0));
        });
        Require(count == 3L * _count, "count checksum");

        long total = 0;
        Measure("aggregate_scan_3x100k", 3 * _count, path, () =>
        {
            for (var i = 0; i < 3; i++)
            {
                using var result = db.Execute("SELECT { total: SUM(*.Value) } FROM documents WHERE Value >= 0");
                Require(result.Read(), "aggregate row");
                total += result.Current["total"].AsInt64;
                Require(!result.Read(), "aggregate single row");
            }
        });
        Require(total == 3 * _documents.Sum(d => (long)d.Value), "aggregate checksum");
    }

    private void SmallTransactions()
    {
        var path = Path.Combine(_root, "small.db");
        using (var db = Open(path))
        {
            var col = db.GetCollection<Document>("documents");
            col.EnsureIndex(x => x.Key, true);
            Measure("single_insert_5k_tx", _small, path, () =>
            {
                foreach (var doc in _documents.Take(_small)) col.Insert(doc);
            });
            Require(col.Count() == _small, "small transaction count");
        }
        using (var db = Open(path))
        {
            var docs = db.GetCollection<Document>("documents").FindAll().ToArray();
            Require(docs.Length == _small && docs.Sum(d => (long)d.Id) == (long)_small * (_small + 1) / 2,
                "small transaction reopen");
        }
    }

    private void Checkpoint()
    {
        var path = Path.Combine(_root, "checkpoint.db");
        using (var db = Open(path))
        {
            // Only this scenario disables automatic checkpointing, equally on both libraries,
            // so the measured checkpoint always has the full insertion's WAL to copy.
            db.CheckpointSize = 0;
            var col = db.GetCollection<Document>("documents");
            col.EnsureIndex(x => x.Key, true);
            Require(db.BeginTrans(), "begin checkpoint setup");
            Require(col.Insert(_documents) == _count, "checkpoint setup count");
            Require(db.Commit(), "commit checkpoint setup");
            Measure("checkpoint_100k", _count, path, db.Checkpoint);
            Verify(col, 0);
        }
        using (var db = Open(path)) Verify(db.GetCollection<Document>("documents"), 0);
    }

    private LiteDatabase Open(string path)
    {
        if (!_record) Console.WriteLine($"{_config} warmup opening {Path.GetFileName(path)}");
        return new LiteDatabase(Connection(path, durable: _config != "dev-os-cache"));
    }

    /// <summary>
    /// Every database of a measured process, the durable writer scaling included, uses these
    /// settings, so the process-wide checkpointSyncs the round records holds for each scenario.
    /// </summary>
    internal static ConnectionString Connection(string path, bool durable)
    {
        var connection = new ConnectionString
        {
            Filename = path, Connection = ConnectionType.Direct,
            Collation = new Collation(127, System.Globalization.CompareOptions.Ordinal)
        };
#if DEV
        connection.DurableCommits = durable;
        // docs/checkpoint-modes.md: set by reflection, so the same harness builds against libraries without it.
        var syncs = Environment.GetEnvironmentVariable("BENCHMARK_CHECKPOINT_SYNCS");
        if (!string.IsNullOrEmpty(syncs))
        {
            var property = typeof(ConnectionString).GetProperty("CheckpointSyncs")
                ?? throw new InvalidOperationException("This LiteDB has no Checkpoint Syncs setting");
            property.SetValue(connection, int.Parse(syncs));
            // Modes 2 and 1 are experimental (D-03); libraries before the opt-in have no such property.
            typeof(ConnectionString).GetProperty("CheckpointSyncsExperimental")?.SetValue(connection, syncs != "4");
        }
#endif
        return connection;
    }

    /// <summary>
    /// The engine runs the requested checkpoint mode. A system-collection query: call it outside
    /// every timer (the open/close scenario times 20 opens and must not time 20 queries).
    /// </summary>
    internal static void VerifyCheckpointMode(LiteDatabase db)
    {
#if DEV
        var syncs = Environment.GetEnvironmentVariable("BENCHMARK_CHECKPOINT_SYNCS");
        if (!string.IsNullOrEmpty(syncs))
            Require(db.GetCollection("$database").FindAll().Single()["checkpointSyncs"].AsInt32 == int.Parse(syncs),
                "the engine runs the requested checkpoint mode");
#endif
    }

    private void Verify(ILiteCollection<Document> col, int deleted)
    {
        var docs = col.FindAll().ToArray();
        Require(docs.Length == _count - deleted, "document count");
        Require(docs.Sum(d => (long)d.Id) == ((long)_count * (_count + 1) - (long)deleted * (deleted + 1)) / 2,
            "document checksum");
        Require(docs.All(d => d.Key == d.Id * 17 && d.Payload == _documents[d.Id - 1].Payload), "document contents");
        foreach (var id in new[] { deleted + 1, _count })
            Require(col.FindOne(Query.EQ("Key", id * 17))?.Id == id, "index after maintenance");
        if (deleted > 0) Require(col.FindById(1) == null, "deleted document absent");
    }

    private void Measure(string scenario, int operations, string path, Action action)
    {
        if (!_record) Console.WriteLine($"{_config} warmup starting {scenario}");
        var measurement = new ScenarioMeasurement();
        action();
        measurement.Stop();
        if (!_record)
        {
            Console.WriteLine($"{_config} warmup finished {scenario}");
            return;
        }
        if (Selected != null && !Selected.Contains(scenario)) return;
        var totalBytes = Directory.GetFiles(_root).Sum(file => new FileInfo(file).Length);
        Samples.Add(new Sample(scenario, measurement.Milliseconds, operations, new FileInfo(path).Length, totalBytes,
            measurement.Gen0, measurement.Gen1, measurement.Gen2, measurement.AllocatedBytes));
        Console.WriteLine($"{_config} {scenario}: {measurement.Milliseconds:F3} ms");
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
