using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Automatic ids mixed with explicit ones, compared with a plain model of the sequence.
    /// </summary>
    public class WritePathSequence_Tests
    {
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void Mixed_ids_rollbacks_drops_and_reopens_follow_the_model(int seed)
        {
            using var file = new TempFile();
            var random = new Random(seed);
            var stored = new SortedDictionary<long, BsonValue>();
            var words = new HashSet<string>();
            long? sequence = null;
            var engine = new LiteEngine(file.Filename);
            try
            {
                for (var step = 0; step < 300; step++)
                {
                    var kind = random.Next(100);
                    if (kind < 45)
                    {
                        var autoId = random.Next(2) == 0 ? BsonAutoId.Int32 : BsonAutoId.Int64;
                        var document = new BsonDocument { ["n"] = step };
                        Action insert = () => engine.Insert("docs", new[] { document }, autoId);
                        if (sequence == null && words.Count > 0)
                        {
                            // The last id is text, so there is no number to continue from.
                            insert.Should().Throw<LiteException>().WithMessage("It's not possible use AutoId=*");
                            continue;
                        }
                        sequence = (sequence ?? (stored.Count == 0 ? 0 : stored.Keys.Last())) + 1;
                        if (stored.ContainsKey(sequence.Value))
                        {
                            // A sequence started by an explicit id beside text ids ignores higher numbers.
                            insert.Should().Throw<LiteException>().WithMessage("Cannot insert duplicate key*");
                            continue;
                        }
                        insert();
                        document["_id"].Type.Should().Be(autoId == BsonAutoId.Int32 ? BsonType.Int32 : BsonType.Int64);
                        document["_id"].AsInt64.Should().Be(sequence.Value);
                        stored.Add(sequence.Value, step);
                    }
                    else if (kind < 75)
                    {
                        var id = random.Next(-50, 50) + (sequence ?? 0);
                        var value = new[] { new BsonValue((int)id), new BsonValue(id), new BsonValue((double)id), new BsonValue((decimal)id) }[random.Next(4)];
                        Action insert = () => engine.Insert("docs", new[] { new BsonDocument { ["_id"] = value, ["n"] = step } }, BsonAutoId.Int32);
                        // A rejected duplicate has already moved the sequence, as before.
                        if (sequence != null) sequence = Math.Max(sequence.Value, id);
                        else sequence = words.Count > 0 || stored.Count == 0 ? id : Math.Max(stored.Keys.Last(), id);
                        if (stored.ContainsKey(id)) insert.Should().Throw<LiteException>();
                        else
                        {
                            insert();
                            stored.Add(id, step);
                        }
                    }
                    else if (kind < 80)
                    {
                        var before = sequence;
                        Action insert = () => engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 1e300 } }, BsonAutoId.Int32);
                        insert.Should().Throw<OverflowException>();
                        sequence = before;
                    }
                    else if (kind < 88)
                    {
                        if (words.Count > 0) continue;
                        // Rolled back ids are not used again.
                        engine.BeginTrans().Should().BeTrue();
                        var documents = Enumerable.Range(0, 3).Select(_ => new BsonDocument()).ToArray();
                        engine.Insert("docs", documents, BsonAutoId.Int64);
                        engine.Rollback();
                        sequence = (sequence ?? (stored.Count == 0 ? 0 : stored.Keys.Last())) + 3;
                        documents[2]["_id"].AsInt64.Should().Be(sequence.Value);
                    }
                    else if (kind < 92 && stored.Count > 0)
                    {
                        engine.Delete("docs", new BsonValue[] { stored.Keys.Last() }).Should().Be(1);
                        stored.Remove(stored.Keys.Last());
                    }
                    else if (kind < 94)
                    {
                        engine.Insert("docs", new[] { new BsonDocument { ["_id"] = "w" + step } }, BsonAutoId.Int32);
                        words.Add("w" + step);
                    }
                    else if (kind < 96)
                    {
                        // A collection that only existed in a rolled back transaction keeps its sequence.
                        if (!engine.DropCollection("docs")) continue;
                        stored.Clear();
                        words.Clear();
                        sequence = null;
                    }
                    else
                    {
                        engine.Dispose();
                        engine = new LiteEngine(file.Filename);
                        sequence = null;
                    }
                }

                var rows = engine.Query("docs", new LiteDB.Query()).ToEnumerable().ToArray();
                rows.Length.Should().Be(stored.Count + words.Count);
                rows.Where(x => x["_id"].IsNumber).Select(x => $"{x["_id"].AsInt64}={x["n"]}").OrderBy(x => x, StringComparer.Ordinal)
                    .Should().Equal(stored.Select(x => $"{x.Key}={x.Value}").OrderBy(x => x, StringComparer.Ordinal));
            }
            finally
            {
                engine.Dispose();
            }
        }

        [Theory]
        [InlineData(BsonAutoId.ObjectId, BsonType.ObjectId)]
        [InlineData(BsonAutoId.Guid, BsonType.Guid)]
        [InlineData(BsonAutoId.Int32, BsonType.Int32)]
        [InlineData(BsonAutoId.Int64, BsonType.Int64)]
        public void Every_automatic_id_type_is_stored_first(BsonAutoId autoId, BsonType type)
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            var documents = Enumerable.Range(0, 50).Select(i => new BsonDocument { ["n"] = i, ["text"] = "t" + i }).ToArray();
            engine.Insert("docs", documents.Take(25), autoId).Should().Be(25);
            engine.Upsert("docs", documents.Skip(25), autoId).Should().Be(25);

            documents.Select(x => x["_id"].Type).Should().OnlyContain(x => x == type);
            documents.Select(x => x["_id"]).Distinct().Should().HaveCount(50);
            var rows = engine.Query("docs", new LiteDB.Query()).ToEnumerable().ToDictionary(x => x["_id"], x => x.AsDocument);
            foreach (var document in documents)
            {
                rows[document["_id"]].AsDocument.Keys.Should().Equal("_id", "n", "text");
                rows[document["_id"]]["n"].Should().Be(document["n"]);
            }
        }

        [Fact]
        public async Task Concurrent_writers_mixing_explicit_and_automatic_ids_never_collide()
        {
            const int Writers = 4, Rounds = 60;
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("docs", BsonAutoId.Int64);
            var highest = 0L;
            var gate = new object();
            var written = new ConcurrentDictionary<long, int>();

            await Task.WhenAll(Enumerable.Range(0, Writers).Select(writer => Task.Run(() =>
            {
                for (var round = 0; round < Rounds; round++)
                {
                    long floor;
                    lock (gate) floor = highest;
                    var tag = writer * 1000 + round;

                    // Fewer automatic ids than the distance between explicit ones, so any duplicate is a defect.
                    var automatic = rows.Insert(new BsonDocument { ["tag"] = tag }).AsInt64;
                    automatic.Should().BeGreaterThan(floor, "explicit ids finished before this insert move the sequence");
                    written.TryAdd(automatic, tag).Should().BeTrue();

                    var id = 1000L * (writer + 1 + round * Writers);
                    rows.Insert(new BsonDocument { ["_id"] = id, ["tag"] = -tag });
                    written.TryAdd(id, -tag).Should().BeTrue();
                    lock (gate) highest = Math.Max(highest, id);
                }
            })));

            rows.FindAll().Select(x => $"{x["_id"].AsInt64}={x["tag"].AsInt32}")
                .Should().Equal(written.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value}"));
        }

        [Fact]
        public async Task The_sequence_itself_loses_no_update_when_threads_race()
        {
            // Writers of one collection hold its lock, so only a direct race reaches the retry loops.
            const int Threads = 4, Rounds = 20000;
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            engine.BeginTrans().Should().BeTrue();
            var snapshot = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Write, "docs", true);
            var next = Method<Func<Snapshot, BsonAutoId, BsonValue>>(engine, "GetSequence");
            var set = Method<Action<Snapshot, BsonValue>>(engine, "SetSequence");
            next(snapshot, BsonAutoId.Int64).AsInt64.Should().Be(1);

            var taken = await Task.WhenAll(Enumerable.Range(0, Threads).Select(thread => Task.Run(() =>
            {
                var values = new long[Rounds];
                for (var i = 0; i < Rounds; i++)
                {
                    values[i] = next(snapshot, BsonAutoId.Int64).AsInt64;
                    if (i % 7 != 0) continue;
                    set(snapshot, values[i] + 3);
                    var after = next(snapshot, BsonAutoId.Int64).AsInt64;
                    if (after <= values[i] + 3) throw new InvalidOperationException($"{after} after explicit {values[i] + 3}");
                }
                return values;
            })));

            taken.SelectMany(x => x).Distinct().Should().HaveCount(Threads * Rounds);
            taken.Should().OnlyContain(x => x.Zip(x.Skip(1), (a, b) => a < b).All(ordered => ordered));
            engine.Rollback();
        }

        internal static T Method<T>(LiteEngine engine, string name) where T : Delegate =>
            (T)typeof(LiteEngine).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).CreateDelegate(typeof(T), engine);
    }
}
