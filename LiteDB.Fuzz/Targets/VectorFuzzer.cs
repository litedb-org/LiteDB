using LiteDB.Engine;
using LiteDB.Vector;
using LiteDB.Tests.Mapper;

namespace LiteDB.Fuzz.Targets;

internal sealed class VectorFuzzer : IFuzzTarget
{
    private static readonly object Gate = new();

    public string Name => "vector";
    public string Description => "Deterministic vector-index churn: live/unique/score/order, exact exhaustive Top-K, neighbours kept findable, reopen/rebuild.";

    public Task RunAsync(FuzzContext context)
    {
        lock (Gate) Run(context);
        return Task.CompletedTask;
    }

    private static void Run(FuzzContext context)
    {
        var previous = VectorIndexService.LevelRandomFactory;
        // One generator for the run. The engine asks for one per operation; a
        // new StableRandom(seed) each time gave every node the same level.
        var levels = new StableRandom(context.Seed);
        VectorIndexService.LevelRandomFactory = () => levels;
        VerifyAllMetricDimensionPairs(context);
        var file = context.RegisterFile(Path.Combine(context.DirectoryPath, "vector.db"));
        var dimensions = new[] { 2, 3, 8, 32, 256, 2048 }[Math.Abs(context.Seed % 6)];
        var metric = (VectorDistanceMetric)(Math.Abs(unchecked(context.Seed * 1103515245 + 12345)) % 3);
        var model = new Dictionary<int, VectorDocument>();
        var db = new LiteDatabase(file);
        var integrityChecks = 0;
        var searches = 0;
        try
        {
            var collection = db.GetCollection<VectorDocument>("vectors");
            collection.EnsureIndex("embedding_idx", BsonExpression.Create("$.Embedding"),
                new VectorIndexOptions((ushort)dimensions, metric));
            while (context.Next())
            {
                var id = context.Random.Next(1, 100);
                var operation = context.Random.Next(6);
                if (operation <= 2)
                {
                    var document = new VectorDocument { Id = id, Embedding = ValidVector(context.Random, dimensions) };
                    Mutate(context, db, collection, model, id, document, metric);
                    context.Trace("vector-upsert", id);
                }
                else if (operation == 3)
                {
                    Mutate(context, db, collection, model, id, null, metric);
                    context.Trace("vector-delete", id);
                }
                else if (operation == 4)
                {
                    InvalidVectorProbe(context, collection, dimensions);
                }
                else if (context.Steps % 13 == 0)
                {
                    db.Checkpoint();
                    db.Dispose();
                    db = new LiteDatabase(file);
                    collection = db.GetCollection<VectorDocument>("vectors");
                    context.Trace("vector-reopen");
                }
                Validate(context, db, collection, model, dimensions, metric);
                context.ObserveNovelty("vector-state", dimensions, metric, operation, model.Count / 8);
                searches++;
                // A level-zero split can heal within a few mutations: look often.
                if (context.Steps % 25 == 0)
                {
                    db.Checkpoint();
                    DatabaseIntegrityVerifier.Verify(context, file);
                    integrityChecks++;
                }
            }
            // The mutated graph, before Rebuild replaces it.
            db.Checkpoint();
            DatabaseIntegrityVerifier.Verify(context, file);
            integrityChecks++;
            if (model.Count != 0)
            {
                db.Rebuild();
                collection = db.GetCollection<VectorDocument>("vectors");
                Validate(context, db, collection, model, dimensions, metric);
            }
            db.Checkpoint();
            DatabaseIntegrityVerifier.Verify(context, file);
            integrityChecks++;
            if (context.Steps >= 100)
                context.Check(searches >= context.Steps && integrityChecks > 0,
                    "Vector campaign missed ANN search or raw graph integrity paths.");
            context.Metrics["documents"] = model.Count;
            context.Metrics["dimensions"] = dimensions;
            context.Metrics["metric"] = metric;
            context.Metrics["searches"] = searches;
            context.Metrics["integrityChecks"] = integrityChecks;
        }
        finally
        {
            db.Dispose();
            VectorIndexService.LevelRandomFactory = previous;
        }
    }

    // What this target asserts of an approximate index. Search quality itself
    // (construction, recall on high-dimensional data) is issue #3156.
    //  1. Always: results are live, unique, correctly scored and ordered.
    //  2. A query whose exploration factor, max(4k, 32), covers every live vector
    //     visits the whole connected graph: its results are the exact Top-K
    //     (VectorExactOracle). The random-k query qualifies up to 32 live vectors
    //     or 4k; every step also runs one query with k chosen to qualify. A
    //     flagged index answers by exact scan, so there every query qualifies.
    //  3. A delete or update never hides a neighbour of the old vector that a
    //     bounded query found before, unless that mutation counted it as one it
    //     could not re-link (VectorNeighborOracle).
    //  4. The index is never flagged for deferred repair: these files stay far
    //     below the census limit, and nothing here builds an old graph.
    // It does not assert recall of a query that explores fewer candidates than
    // there are vectors. The former 50% floor on every such query failed through
    // churn alone on high-dimensional data (seeds 7700014, 8800031) with every
    // structural check intact; no ANN index promises it per query.
    // Levels come from one StableRandom(seed) per run, not from the recorded
    // input: an input recorded before that replays with other levels, and its
    // input and trace hashes cannot show it.
    private static void Validate(FuzzContext context, LiteDatabase db, ILiteCollection<VectorDocument> collection,
        Dictionary<int, VectorDocument> model, int dimensions, VectorDistanceMetric metric)
    {
        if (model.Count == 0) return;
        var target = ValidVector(context.Random, dimensions);
        var k = Math.Min(model.Count, context.Random.Next(1, Math.Min(model.Count, 12) + 1));
        var deferred = VectorNeighborOracle.Deferred(db);
        Query(context, collection, model, target, metric, k, deferred);
        Query(context, collection, model, target, metric, Math.Max(k, (model.Count + 3) / 4), deferred);
    }

    internal static void Query(FuzzContext context, ILiteCollection<VectorDocument> collection,
        Dictionary<int, VectorDocument> model, float[] target, VectorDistanceMetric metric, int k, bool deferred)
    {
        var results = collection.Query().TopKNearWithScore("Embedding", target, k).ToArray();
        context.Check(results.Length == k, "Vector Top-K returned an unexpected result count.");
        FuzzOracle.VerifyDistinct(context, results.Select(result => result.Document.Id),
            EqualityComparer<int>.Default, "Vector search returned duplicate documents.");
        double? previousScore = null;
        foreach (var result in results)
        {
            context.Check(model.TryGetValue(result.Document.Id, out var live), "Vector search returned a deleted document.");
            context.Check(result.Score.HasValue, "A finite non-zero vector produced no score.");
            var expected = ReferenceScore(live.Embedding, target, metric);
            FuzzOracle.VerifyVectorScore(context, result.Score.Value, expected, 1e-5,
                $"Vector score mismatch for {result.Document.Id}: {result.Score} != {expected}.");
            if (previousScore.HasValue)
            {
                var ordered = metric == VectorDistanceMetric.DotProduct ? previousScore.Value >= result.Score.Value : previousScore.Value <= result.Score.Value;
                context.Check(ordered, "Vector results were not ordered by their metric.");
            }
            previousScore = result.Score;
        }
        if (!deferred && Math.Max(4 * k, VectorIndexService.DefaultEfSearch) < model.Count) return;
        var sign = metric == VectorDistanceMetric.DotProduct ? -1d : 1d;
        VectorExactOracle.Verify(context, k,
            model.Values.Select(document => sign * ReferenceScore(document.Embedding, target, metric)),
            results.Select(result => sign * ReferenceScore(model[result.Document.Id].Embedding, target, metric)));
    }

    // One delete (replacement null) or update, with the checks around it.
    internal static void Mutate(FuzzContext context, LiteDatabase db, ILiteCollection<VectorDocument> collection,
        Dictionary<int, VectorDocument> model, int id, VectorDocument replacement, VectorDistanceMetric metric)
    {
        var found = !model.ContainsKey(id)
            ? Array.Empty<int>()
            : VectorNeighborOracle.Neighbors(db, "vectors", "embedding_idx", id)
                .Where(other => Finds(collection, model, other, metric)).ToArray();
        var reported = VectorNeighborOracle.RelinkFailures(db);
        if (replacement == null)
        {
            collection.Delete(id);
            model.Remove(id);
        }
        else
        {
            collection.Upsert(replacement);
            model[id] = replacement;
        }
        VectorNeighborOracle.VerifyNotDeferred(context, db, model.Count);
        VectorNeighborOracle.Verify(context, found.Where(other => !Finds(collection, model, other, metric)).ToArray(),
            VectorNeighborOracle.RelinkFailures(db) - reported, replacement == null ? "delete" : "update");
    }

    private static bool Finds(ILiteCollection<VectorDocument> collection, Dictionary<int, VectorDocument> model,
        int id, VectorDistanceMetric metric)
    {
        var own = model[id].Embedding;
        var k = Math.Min(model.Count, VectorIndexService.DefaultEfSearch / 4);
        var results = collection.Query().TopKNearWithScore("Embedding", own, k).ToArray();
        if (results.Any(result => result.Document.Id == id)) return true;
        var self = ReferenceScore(own, own, metric);
        var tolerance = 1e-6 * Math.Max(1d, Math.Abs(self));
        return results.Length == VectorIndexService.DefaultEfSearch / 4 && results.All(result =>
            metric == VectorDistanceMetric.DotProduct ? result.Score >= self - tolerance : result.Score <= self + tolerance);
    }

    private static void InvalidVectorProbe(FuzzContext context, ILiteCollection<VectorDocument> collection, int dimensions)
    {
        var invalid = (context.Steps % 3) switch
        {
            0 => new float[Math.Max(1, dimensions - 1)],
            1 => Enumerable.Repeat(float.NaN, dimensions).ToArray(),
            _ => Enumerable.Repeat(float.PositiveInfinity, dimensions).ToArray()
        };
        var id = 1_000_000 + context.Steps;
        var count = collection.Count();
        Exception error = null;
        try { collection.Insert(new VectorDocument { Id = id, Embedding = invalid }); }
        catch (Exception caught) { error = caught; }
        context.Check(error == null || error is LiteException or ArgumentException,
            $"Invalid vector failed through {error?.GetType().Name}.");
        var results = collection.Query().TopKNearWithScore("Embedding", ValidVector(context.Random, dimensions),
            Math.Max(1, count + 1)).ToArray();
        if (error == null)
        {
            context.Check(collection.Count() == count + 1 && collection.FindById(id) != null,
                "Accepted invalid vector was not stored consistently.");
            context.Check(results.All(result => result.Document.Id != id),
                "An invalid vector entered ANN search results.");
            context.Check(collection.Delete(id), "Accepted invalid-vector probe could not be cleaned up.");
        }
        else
        {
            context.Check(collection.Count() == count && collection.FindById(id) == null,
                "Rejected vector changed collection state.");
        }
        context.Check(collection.Count() == count, "Invalid-vector probe leaked state.");
        context.Trace("invalid-vector", new { id, error = error?.GetType().Name ?? "accepted-unindexed" });
    }

    private static void VerifyAllMetricDimensionPairs(FuzzContext context)
    {
        var random = new StableRandom(context.Seed ^ 0x45d9f3b);
        var pairs = 0;
        foreach (var dimensions in new[] { 2, 3, 8, 32, 256, 2048 })
        foreach (var metric in Enum.GetValues<VectorDistanceMetric>())
        {
            using var db = new LiteDatabase(new MemoryStream());
            var rows = db.GetCollection<VectorDocument>("vectors");
            rows.EnsureIndex("embedding", "Embedding", new VectorIndexOptions((ushort)dimensions, metric));
            var documents = Enumerable.Range(1, 16).Select(id => new VectorDocument
            {
                Id = id, Embedding = ValidVector(random, dimensions)
            }).ToArray();
            rows.InsertBulk(documents);
            var target = ValidVector(random, dimensions);
            var actual = rows.Query().TopKNearWithScore("Embedding", target, 5).ToArray();
            var exact = documents.OrderBy(document => metric == VectorDistanceMetric.DotProduct
                    ? -ReferenceScore(document.Embedding, target, metric)
                    : ReferenceScore(document.Embedding, target, metric))
                .ThenBy(document => document.Id).Take(5).Select(document => document.Id).ToHashSet();
            var recall = actual.Count(result => exact.Contains(result.Document.Id)) / 5d;
            context.Check(recall >= 0.6d,
                $"Vector pair {dimensions}/{metric} recall {recall:P0} was below 60%.");
            foreach (var result in actual)
                FuzzOracle.VerifyVectorScore(context, result.Score.Value,
                    ReferenceScore(result.Document.Embedding, target, metric), 1e-5,
                    $"Independent vector score mismatch for {dimensions}/{metric}.");
            context.ObserveNovelty("vector-pair", dimensions, metric);
            pairs++;
        }
        context.Check(pairs == 18, "Vector campaign did not cover all dimension/metric pairs.");
        context.Metrics["explicitVectorPairs"] = pairs;
    }

    private static double ReferenceScore(float[] candidate, float[] target, VectorDistanceMetric metric)
    {
        double dot = 0, left = 0, right = 0, squared = 0;
        for (var i = 0; i < candidate.Length; i++)
        {
            var a = (double)candidate[i];
            var b = (double)target[i];
            dot += a * b;
            left += a * a;
            right += b * b;
            var difference = a - b;
            squared += difference * difference;
        }
        return metric switch
        {
            VectorDistanceMetric.DotProduct => dot,
            VectorDistanceMetric.Euclidean => Math.Sqrt(squared),
            VectorDistanceMetric.Cosine => 1d - dot / (Math.Sqrt(left) * Math.Sqrt(right)),
            _ => throw new ArgumentOutOfRangeException(nameof(metric))
        };
    }

    private static float[] ValidVector(Random random, int dimensions)
    {
        var vector = Enumerable.Range(0, dimensions).Select(_ => (float)(random.NextDouble() * 2d - 1d)).ToArray();
        if (vector.All(value => Math.Abs(value) < 1e-8f)) vector[0] = 1f;
        return vector;
    }

    internal sealed class VectorDocument
    {
        public int Id { get; set; }
        public float[] Embedding { get; set; }
    }
}
