using System.Linq.Expressions;
using AllocationReport;
using LiteDB;

namespace SpeedReport;

/// <summary>
/// Splits one index lookup into building the expression and running the query, for each way of writing it.
/// Every scenario that puts values into the text gets keys no other scenario uses.
/// </summary>
internal static class LookupPhases
{
    /// <summary>Slot 0 is the warmup; the program measures three more.</summary>
    private const int Slots = 4;
    private const int Passes = 10;

    public static IEnumerable<Scenario> Build(LiteDatabase db, ILiteCollection<SmallEntity> col, Sizes sizes)
    {
        var count = sizes.Seed / 40; // ten groups of literal keys
        var literal = new KeySlots(sizes.Seed, count, seed: 77);
        var points = new KeySlots(sizes.Seed, sizes.Points, seed: 5021);
        var parser = new ParseOnly();
        var keys = Array.Empty<int>();
        var prebuilt = Array.Empty<BsonExpression>();
        var group = 0;
        BsonExpression? last = null;

        Scenario Literal(string name, Action<int> one)
        {
            var mine = group++;
            Check.That(mine < 10, "enough unused keys");
            return new Scenario(name, count, 1, _ => { foreach (var key in keys) one(key); })
            {
                Prepare = slot => keys = literal.Slot(mine * Slots + slot).Select(id => id * 17).ToArray()
            };
        }
        // Expressions built in well under ten microseconds need more repetitions than lookups for the same loop length.
        Scenario Reusable(string name, Action<int> one, int passes = 1) =>
            new(name, sizes.Points * passes, 1, _ =>
            {
                for (var pass = 0; pass < passes; pass++)
                    foreach (var key in keys) one(key);
            })
            {
                Prepare = slot => keys = points.Slot(slot).Select(id => id * 17).ToArray()
            };
        void Found(SmallEntity? entity, int key) => Check.That(entity?.Key == key, "lookup result");
        void Row(IBsonDataReader reader, int key)
        {
            using (reader) Check.That(reader.Read() && reader.Current["Key"].AsInt32 == key && !reader.Read(), "SQL result");
        }

        // Building only.
        yield return Literal("build_query_eq", key => last = Query.EQ("Key", key));
        yield return Reusable("build_query_eq_same_value", _ => last = Query.EQ("Key", 17), passes: 20);
        yield return Reusable("build_parse_only", key => last = parser.Parse("Key = " + key), passes: 4);
        yield return Reusable("build_parameter", key => last = BsonExpression.Create("Key = @0", new BsonValue(key)), passes: 20);
        yield return Reusable("build_linq", key =>
        {
            Expression<Func<SmallEntity, bool>> predicate = x => x.Key == key;
            last = db.Mapper.GetExpression(predicate);
        }, passes: 5);

        // Running only: the same expressions, built before the timer.
        var prebuiltGroup = group++;
        yield return new Scenario("run_prebuilt_query_eq", count * Passes, 1, _ =>
        {
            for (var pass = 0; pass < Passes; pass++)
                for (var i = 0; i < keys.Length; i++) Found(col.FindOne(prebuilt[i]), keys[i]);
        })
        {
            Prepare = slot =>
            {
                keys = literal.Slot(prebuiltGroup * Slots + slot).Select(id => id * 17).ToArray();
                prebuilt = keys.Select(key => Query.EQ("Key", key)).ToArray();
            }
        };

        // Complete lookups.
        yield return Literal("find_query_eq", key => Found(col.FindOne(Query.EQ("Key", key)), key));
        yield return Literal("find_text", key => Found(col.FindOne("Key = " + key), key));
        yield return Literal("find_query_between", key => Found(col.FindOne(Query.Between("Key", key, key)), key));
        yield return Literal("find_query_in", key => Found(col.FindOne(Query.In("Key", new BsonValue(key))), key));
        yield return Literal("find_sql_text", key => Row(db.Execute($"SELECT $ FROM {Catalog.ReadName} WHERE Key = {key}"), key));
        yield return Reusable("find_sql_parameter", key =>
            Row(db.Execute($"SELECT $ FROM {Catalog.ReadName} WHERE Key = @0", new BsonValue(key)), key));
        yield return Reusable("find_parameter", key => Found(col.FindOne("Key = @0", new BsonValue(key)), key));
        yield return Reusable("find_linq", key => Found(col.FindOne(x => x.Key == key), key));

        // The proposed change, emulated: the value needs no compilation, and the predicate fails if it is executed.
        yield return Reusable("find_emulated_deferral", key => Found(col.FindOne(parser.WithoutCompiling("Key = " + key, key)), key));
        GC.KeepAlive(last);
    }
}
