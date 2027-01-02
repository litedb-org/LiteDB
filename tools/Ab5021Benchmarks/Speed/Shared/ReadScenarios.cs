using LiteDB;

namespace SpeedReport;

/// <summary>
/// Reads over ids 1..seed with Key = id * 17 (unique index) and Value uniform in 0..999 (no index).
/// <paramref name="values"/>[i] is the Value of id i + 1. Every scenario checks its result.
/// </summary>
internal static class ReadScenarios
{
    public static IEnumerable<Scenario> Build<T>(Access<T> api, int[] values, Sizes sizes)
    {
        var col = api.Collection;
        var points = new KeySlots(sizes.Seed, sizes.Points, seed: 5021);
        var literals = new KeySlots(sizes.Seed, sizes.Literals, seed: 1205);
        var ids = Array.Empty<int>();
        var bsonIds = Array.Empty<BsonValue>();
        void Points(int slot)
        {
            ids = points.Slot(slot);
            bsonIds = ids.Select(id => new BsonValue(id)).ToArray();
        }

        yield return new Scenario("find_by_id", sizes.Points, 1, _ =>
        {
            for (var i = 0; i < bsonIds.Length; i++) Check.That(api.Id(col.FindById(bsonIds[i])) == ids[i], "find by id");
        }) { Prepare = Points };

        yield return new Scenario("index_query_eq", sizes.Literals, 1, _ =>
        {
            foreach (var id in ids) Check.That(api.Id(col.FindOne(Query.EQ("Key", id * 17))) == id, "Query.EQ");
        }) { Prepare = slot => ids = literals.Slot(slot) };

        yield return new Scenario("index_parameter", sizes.Points, 1, _ =>
        {
            foreach (var id in ids) Check.That(api.Id(col.FindOne("Key = @0", new BsonValue(id * 17))) == id, "parameter");
        }) { Prepare = Points };

        if (api.FindByKeyLinq != null)
        {
            yield return new Scenario("index_linq", sizes.Points, 1, _ =>
            {
                foreach (var id in ids) Check.That(api.Id(api.FindByKeyLinq(id * 17)) == id, "LINQ");
            }) { Prepare = Points };
        }

        var idSum = (long)sizes.Seed * (sizes.Seed + 1) / 2;
        var selected = values.Select((value, index) => (value, id: index + 1)).Where(x => x.value >= 990).Sum(x => (long)x.id);
        yield return new Scenario("filter_1pct", sizes.Scans, sizes.Seed, _ => Repeat(sizes.Scans, () =>
            Check.That(api.WhereValueAtLeast(990).Sum(item => (long)api.Id(item)) == selected, "filter")));

        // Every document matches. Compared with read_all it shows what the filter costs when it rejects nothing.
        yield return new Scenario("filter_all", sizes.FullReads, sizes.Seed, _ => Repeat(sizes.FullReads, () =>
            Check.That(api.WhereValueAtLeast(0).Sum(item => (long)api.Id(item)) == idSum, "filter that matches everything")));

        var counted = values.Count(value => value >= 500);
        yield return new Scenario("count_filter", sizes.Scans, sizes.Seed, _ => Repeat(sizes.Scans, () =>
            Check.That(api.CountValueAtLeast(500) == counted, "count")));

        var smallest = values.OrderBy(value => value).Take(10).ToArray();
        yield return new Scenario("sort_top10", sizes.Scans, sizes.Seed, _ => Repeat(sizes.Scans, () =>
            Check.That(api.FirstTenByValue().Select(api.Value).SequenceEqual(smallest), "sort")));

        var valueSum = values.Sum(value => (long)value);
        yield return new Scenario("projection", sizes.Scans, sizes.Seed, _ => Repeat(sizes.Scans, () =>
            Check.That(api.ProjectValue().Sum(value => (long)value) == valueSum, "projection")));

        yield return new Scenario("read_all", sizes.FullReads, sizes.Seed, _ => Repeat(sizes.FullReads, () =>
            Check.That(col.FindAll().Sum(item => (long)api.Id(item)) == idSum, "read all")));
    }

    private static void Repeat(int count, Action action)
    {
        for (var i = 0; i < count; i++) action();
    }
}

/// <summary>
/// Hands every slot other ids, in random order without repetition until the collection is used up. A literal
/// lookup must see new values in each window: 5.0.21 never forgets an expression text it has compiled.
/// </summary>
internal sealed class KeySlots
{
    private readonly int[] _ids;
    private readonly int _count;

    public KeySlots(int documents, int count, int seed)
    {
        _count = count;
        _ids = Enumerable.Range(1, documents).ToArray();
        var random = new Random(seed);
        for (var i = _ids.Length - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (_ids[i], _ids[j]) = (_ids[j], _ids[i]);
        }
    }

    public int[] Slot(int slot) => Enumerable.Range(0, _count).Select(i => _ids[(slot * _count + i) % _ids.Length]).ToArray();
}
