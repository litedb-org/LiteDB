using LiteDB;

namespace AllocationReport;

/// <summary>
/// Read scenarios over a seeded collection: ids 1..seed, Key = id * 17 (unique index), Value
/// uniform in 0..999 (unindexed). Every scenario checks its result.
/// </summary>
internal static class ReadScenarios
{
    public static IEnumerable<Scenario> Typed<T>(string api, string entity, LiteDatabase db, ILiteCollection<T> col, ILiteCollection<T> single, TypedQueries<T> q,
        int seed, int points, int expectedAtLeast990, int expectedAtLeast500, int minValue)
    {
        var random = new Random(5021);
        var ids = Enumerable.Range(0, points).Select(_ => random.Next(1, seed + 1)).ToArray();
        var bsonIds = ids.Select(id => new BsonValue(id)).ToArray();
        var scans = 5;
        var rangeStarts = Enumerable.Range(0, points / 10).Select(_ => random.Next(1, seed - 100) * 17).ToArray();

        yield return new Scenario(api, entity, "find_by_id", points, 1, () =>
        {
            for (var i = 0; i < bsonIds.Length; i++) Check.That(q.Id(col.FindById(bsonIds[i])) == ids[i], "find by id");
        });
        yield return new Scenario(api, entity, "find_by_id_1doc", points, 1, () =>
        {
            var one = new BsonValue(1);
            for (var i = 0; i < points; i++) Check.That(q.Id(single.FindById(one)) == 1, "find by id, one document");
        });
        yield return new Scenario(api, entity, "find_by_id_in_tx", points, 1, () =>
        {
            Check.That(db.BeginTrans(), "begin");
            for (var i = 0; i < bsonIds.Length; i++) Check.That(q.Id(col.FindById(bsonIds[i])) == ids[i], "find by id in transaction");
            db.Commit();
        });
        yield return new Scenario(api, entity, "query_index_eq", points, 1, () =>
        {
            foreach (var id in ids) Check.That(q.Id(col.FindOne(q.KeyEquals(id * 17))) == id, "indexed query");
        });
        yield return new Scenario(api, entity, "exists_index_eq", points, 1, () =>
        {
            foreach (var id in ids) Check.That(col.Exists(q.KeyEquals(id * 17)), "exists");
        });
        yield return new Scenario(api, entity, "scan_filter_1pct", scans, seed, () =>
        {
            for (var i = 0; i < scans; i++)
            {
                var count = 0;
                foreach (var item in col.Find(q.ValueAtLeast(990))) count++;
                Check.That(count == expectedAtLeast990, "scan filter count");
            }
        });
        yield return new Scenario(api, entity, "scan_all", 2, seed, () =>
        {
            for (var i = 0; i < 2; i++)
            {
                var count = 0;
                foreach (var item in col.FindAll()) count++;
                Check.That(count == seed, "scan all count");
            }
        });
        yield return new Scenario(api, entity, "count_filter", scans, seed, () =>
        {
            for (var i = 0; i < scans; i++) Check.That(col.Count(q.ValueAtLeast(500)) == expectedAtLeast500, "count");
        });
        yield return new Scenario(api, entity, "projection_range", rangeStarts.Length, 100, () =>
        {
            foreach (var lo in rangeStarts)
            {
                var values = col.Query().Where(q.KeyRange(lo, lo + 100 * 17)).Select(q.ValueOf()).ToList();
                Check.That(values.Count == 100, "projection count");
            }
        });
        yield return new Scenario(api, entity, "order_by_top10", scans, seed, () =>
        {
            for (var i = 0; i < scans; i++)
            {
                var top = col.Query().OrderBy(q.ValueOf()).Limit(10).ToList();
                Check.That(top.Count == 10 && q.Value(top[0]) == minValue, "order by");
            }
        });
    }

    public static IEnumerable<Scenario> Documents(string entity, string name, LiteDatabase db, ILiteCollection<BsonDocument> col, ILiteCollection<BsonDocument> single,
        int seed, int points, int expectedAtLeast990, int expectedAtLeast500, int minValue, bool transactions)
    {
        var random = new Random(5021);
        var ids = Enumerable.Range(0, points).Select(_ => random.Next(1, seed + 1)).ToArray();
        var bsonIds = ids.Select(id => new BsonValue(id)).ToArray();
        var scans = 5;
        var rangeStarts = Enumerable.Range(0, points / 10).Select(_ => random.Next(1, seed - 100) * 17).ToArray();
        const string api = "doc";

        yield return new Scenario(api, entity, "find_by_id", points, 1, () =>
        {
            for (var i = 0; i < bsonIds.Length; i++) Check.That(col.FindById(bsonIds[i])["_id"].AsInt32 == ids[i], "find by id");
        });
        yield return new Scenario(api, entity, "find_by_id_1doc", points, 1, () =>
        {
            var one = new BsonValue(1);
            for (var i = 0; i < points; i++) Check.That(single.FindById(one)["_id"].AsInt32 == 1, "find by id, one document");
        });
        yield return new Scenario(api, entity, "find_by_id_in_tx", points, 1, () =>
        {
            Check.That(db.BeginTrans(), "begin");
            for (var i = 0; i < bsonIds.Length; i++)
                Check.That(col.FindById(bsonIds[i])["_id"].AsInt32 == ids[i], "find by id in transaction");
            db.Commit();
        });
        yield return new Scenario(api, entity, "query_index_eq", points, 1, () =>
        {
            foreach (var id in ids) Check.That(col.FindOne(Query.EQ("Key", id * 17))["_id"].AsInt32 == id, "indexed query");
        });
        yield return new Scenario(api, entity, "exists_index_eq", points, 1, () =>
        {
            foreach (var id in ids) Check.That(col.Exists(Query.EQ("Key", id * 17)), "exists");
        });
        yield return new Scenario(api, entity, "scan_filter_1pct", scans, seed, () =>
        {
            for (var i = 0; i < scans; i++)
            {
                var count = 0;
                foreach (var doc in col.Find(Query.GTE("Value", 990))) count++;
                Check.That(count == expectedAtLeast990, "scan filter count");
            }
        });
        yield return new Scenario(api, entity, "scan_all", 2, seed, () =>
        {
            for (var i = 0; i < 2; i++)
            {
                var count = 0;
                foreach (var doc in col.FindAll()) count++;
                Check.That(count == seed, "scan all count");
            }
        });
        yield return new Scenario(api, entity, "count_filter", scans, seed, () =>
        {
            for (var i = 0; i < scans; i++) Check.That(col.Count(Query.GTE("Value", 500)) == expectedAtLeast500, "count");
        });
        yield return new Scenario(api, entity, "projection_range", rangeStarts.Length, 100, () =>
        {
            foreach (var lo in rangeStarts)
            {
                var values = col.Query().Where(Query.And(Query.GTE("Key", lo), Query.LT("Key", lo + 100 * 17)))
                    .Select(BsonExpression.Create("$.Value")).ToList();
                Check.That(values.Count == 100, "projection count");
            }
        });
        yield return new Scenario(api, entity, "order_by_top10", scans, seed, () =>
        {
            for (var i = 0; i < scans; i++)
            {
                var top = col.Query().OrderBy(BsonExpression.Create("$.Value")).Limit(10).ToList();
                Check.That(top.Count == 10 && top[0]["Value"].AsInt32 == minValue, "order by");
            }
        });

        if (!transactions) yield break;

        yield return new Scenario(api, entity, "sql_find_by_id", points, 1, () =>
        {
            foreach (var id in ids)
            {
                using var reader = db.Execute($"SELECT $ FROM {name} WHERE _id = @0", new BsonValue(id));
                Check.That(reader.Read() && reader.Current["_id"].AsInt32 == id, "sql by id");
            }
        });
        yield return new Scenario(api, entity, "tx_empty", points, 0, () =>
        {
            for (var i = 0; i < points; i++)
            {
                Check.That(db.BeginTrans(), "begin");
                db.Commit();
            }
        });
#if DEV
        yield return new Scenario(api, entity, "tx_handle_empty", points, 0, () =>
        {
            for (var i = 0; i < points; i++)
            {
                using var transaction = db.BeginTransaction();
                transaction.Commit();
            }
        });
        yield return new Scenario(api, entity, "tx_handle_find_by_id", points, 1, () =>
        {
            for (var i = 0; i < points; i++)
            {
                using var transaction = db.BeginTransaction();
                Check.That(transaction.GetCollection(name).FindById(bsonIds[i])["_id"].AsInt32 == ids[i], "tx find");
                transaction.Commit();
            }
        });
#endif
    }
}
