using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Random changes inside loops over every kind of query, compared with a plain in-memory model: a row that matched
    /// when the loop started is returned once, in the order of the start, unless it was deleted or changed so that it does
    /// not match anymore. New rows are never returned. Rows with equal keys have no order of their own: only IN, which
    /// looks up one key after the other while the loop runs, can return them in another order than an earlier query.
    /// </summary>
    public class Issue3195_Model_Tests
    {
        private sealed class Shape
        {
            public string Index;
            public Func<ILiteCollection<BsonDocument>, ILiteQueryable<BsonDocument>> Query;
            public Func<BsonDocument, bool> Matches = x => true;
            public string Select;
            public int Offset;
            public int Limit = int.MaxValue;
            public Func<BsonDocument, BsonValue> EqualKeys; // orders the rows, when those with an equal key have no order
        }

        private static readonly Dictionary<string, Shape> _shapes = new Dictionary<string, Shape>
        {
            ["all"] = new Shape { Index = "_id", Query = c => c.Query() },
            ["id-descending"] = new Shape { Index = "_id", Query = c => c.Query().OrderByDescending("_id") },
            ["id-range"] = new Shape { Index = "_id", Query = c => c.Query().Where("_id > 5 AND _id < 45"), Matches = x => x["_id"] > 5 && x["_id"] < 45 },
            ["range"] = new Shape { Index = "n", Query = c => c.Query().Where("n BETWEEN 3 AND 12"), Matches = x => x["n"] >= 3 && x["n"] <= 12 },
            ["range-descending"] = new Shape { Index = "n", Query = c => c.Query().Where("n >= 3").OrderByDescending("n"), Matches = x => x["n"] >= 3 },
            ["equals"] = new Shape { Index = "n", Query = c => c.Query().Where("n = 4"), Matches = x => x["n"] == 4 },
            ["in"] = new Shape { Index = "n", Query = c => c.Query().Where("n IN [2,4,6,8,9]"), Matches = x => new[] { 2, 4, 6, 8, 9 }.Contains(x["n"].AsInt32), EqualKeys = x => x["n"] },
            ["not-equals"] = new Shape { Index = "n", Query = c => c.Query().Where("n != 4"), Matches = x => x["n"] != 4 },
            ["unique"] = new Shape { Index = "code", Query = c => c.Query().OrderBy("code") },
            ["like"] = new Shape { Index = "name", Query = c => c.Query().Where("name LIKE 'a%'"), Matches = x => x["name"].AsString.StartsWith("a") },
            ["multikey"] = new Shape { Index = "tags", Query = c => c.Query().Where("$.tags[*] ANY > 4"), Matches = x => x["tags"].AsArray.Any(t => t > 4) },
            ["filter"] = new Shape { Index = "_id", Query = c => c.Query().Where("free < 60"), Matches = x => x["free"] < 60 },
            ["computed-filter"] = new Shape { Index = "_id", Query = c => c.Query().Where("LENGTH(UPPER(name)) + free < 60"), Matches = x => x["name"].AsString.Length + x["free"].AsInt32 < 60 },
            ["index-and-filter"] = new Shape { Index = "n", Query = c => c.Query().Where("n >= 3").Where("free < 70"), Matches = x => x["n"] >= 3 && x["free"] < 70 },
            ["window"] = new Shape { Index = "_id", Query = c => c.Query(), Offset = 5, Limit = 20 },
            ["filter-window"] = new Shape { Index = "_id", Query = c => c.Query().Where("free < 80"), Matches = x => x["free"] < 80, Offset = 3, Limit = 20 },
            ["sort"] = new Shape { Index = "_id", Query = c => c.Query().Where("free < 80").OrderBy("free"), Matches = x => x["free"] < 80 },
            ["sort-computed"] = new Shape { Index = "_id", Query = c => c.Query().OrderBy("LENGTH(name) * 100 + free") },
            ["sort-two"] = new Shape { Index = "_id", Query = c => c.Query().OrderBy("n % 3").ThenByDescending("free") },
            ["sort-top"] = new Shape { Index = "n", Query = c => c.Query().Where("n > 2").OrderBy("free"), Matches = x => x["n"] > 2, Limit = 15 },
            ["sort-top-computed"] = new Shape { Index = "_id", Query = c => c.Query().OrderBy("LENGTH(name) * 100 + free"), Limit = 15 },
            ["sort-computed-filter"] = new Shape { Index = "_id", Query = c => c.Query().Where("free < 80").OrderBy("LENGTH(name) * 100 + free"), Matches = x => x["free"] < 80 },
            ["include"] = new Shape { Index = "n", Query = c => c.Query().Include("$.other").Where("n > 2"), Matches = x => x["n"] > 2 },
            ["include-filter"] = new Shape { Index = "_id", Query = c => c.Query().Include("$.other").Where("$.other.v < 3"), Matches = x => x["other"]["$id"] < 3 },
            ["include-sort"] = new Shape { Index = "_id", Query = c => c.Query().Include("$.other").OrderBy("$.other.v") },
            ["projection"] = new Shape { Index = "n", Query = c => c.Query().Where("n > 2"), Matches = x => x["n"] > 2, Select = "{ _id: _id, free: free }" },
            ["key-only"] = new Shape { Index = "_id", Query = c => c.Query().Where("_id > 5"), Matches = x => x["_id"] > 5, Select = "{ _id: _id }" },
            ["key-only-sort"] = new Shape { Index = "_id", Query = c => c.Query().OrderBy("_id % 7"), Select = "{ _id: _id }" },
            ["source"] = new Shape { Index = "_id", Query = c => c.Query(), Select = "*" },
        };

        public static IEnumerable<object[]> Shapes() => _shapes.Keys.Select(x => new object[] { x });

        [Theory]
        [MemberData(nameof(Shapes))]
        public void Loop_returns_the_rows_of_its_start(string name)
        {
            for (var seed = 0; seed < 6; seed++)
            {
                new Run(name, _shapes[name], seed).Execute();
            }
        }

        private sealed class Run
        {
            private readonly string _because;
            private readonly Shape _shape;
            private readonly int _seed;
            private readonly Random _random;
            private readonly Dictionary<int, BsonDocument> _model = new Dictionary<int, BsonDocument>();
            private readonly HashSet<int> _gone = new HashSet<int>();
            private int _nextId = 1000;

            public Run(string name, Shape shape, int seed)
            {
                _shape = shape;
                _seed = seed;
                _random = new Random(seed);
                _because = $"{name}, seed {seed}";
            }

            public void Execute()
            {
                using var data = new MemoryStream();
                using var log = new MemoryStream();

                // a small limit writes and drops the pages of the transaction many times inside the loop
                using (var engine = new LiteEngine(new EngineSettings { DataStream = data, LogStream = log, TransactionPageLimit = _seed % 3 == 0 ? 8 : 1000 }))
                using (var db = new LiteDatabase(engine, disposeOnClose: false))
                {
                    var rows = this.Seed(db);
                    this.Loop(db, rows);
                    this.AssertStored(rows);
                }

                using (var reopened = new LiteDatabase(data, null, log)) this.AssertStored(reopened.GetCollection("rows"));
            }

            private ILiteCollection<BsonDocument> Seed(LiteDatabase db)
            {
                db.GetCollection("others").Insert(Enumerable.Range(0, 7).Select(i => new BsonDocument { ["_id"] = i, ["v"] = i }));
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("n");
                rows.EnsureIndex("code", true);
                rows.EnsureIndex("name");
                rows.EnsureIndex("tags", "$.tags[*]");
                rows.Insert(Enumerable.Range(1, 60).Select(this.Create));
                return rows;
            }

            private void Loop(LiteDatabase db, ILiteCollection<BsonDocument> rows)
            {
                var forUpdate = _seed % 4 == 1;
                ILiteQueryable<BsonDocument> Query()
                {
                    var query = _shape.Query(rows);
                    query.Offset(_shape.Offset).Limit(_shape.Limit);
                    if (forUpdate) query.ForUpdate();
                    return query;
                }

                Query().GetPlan()["index"]["name"].AsString.Should().Be(_shape.Index, _because);

                db.BeginTrans().Should().BeTrue();
                if (!forUpdate) this.Update(rows, 60); // creates the write snapshot

                // read before any change; its members are checked with LINQ
                var start = Query().ToEnumerable().Select(x => x["_id"].AsInt32).ToList();
                var matching = _model.Values.Where(_shape.Matches).Select(x => x["_id"].AsInt32).ToList();
                if (_shape.Limit < int.MaxValue) start.Should().OnlyHaveUniqueItems().And.BeSubsetOf(matching, _because)
                    .And.HaveCount(Math.Min(_shape.Limit, matching.Count - _shape.Offset), _because);
                else start.Should().BeEquivalentTo(matching, _because);
                start.Count.Should().BeGreaterThan(0, _because);
                var keys = _shape.EqualKeys == null ? null : start.ToDictionary(x => x, x => _shape.EqualKeys(_model[x]));

                var position = -1;
                var results = _shape.Select == null ? Query().ToEnumerable() : Query().Select(_shape.Select).ToEnumerable();

                foreach (var result in results)
                {
                    var id = result["_id"].AsInt32;
                    position = this.NextExpected(start, position);
                    position.Should().BeLessThan(start.Count, "row {0} is unexpected in {1}", id, _because);
                    if (keys != null)
                    {
                        // any row of the same key that is still due may come now
                        var found = start.IndexOf(id, position);
                        found.Should().BeGreaterThanOrEqualTo(position, "row {0} is unexpected in {1}", id, _because);
                        keys[id].Should().Be(keys[start[position]], _because);
                        start.RemoveAt(found);
                        start.Insert(position, id);
                    }
                    id.Should().Be(start[position], _because);
                    if (_shape.Select == null) result["payload"].Should().Be(_model[id]["payload"], _because);
                    if (_shape.Select == null || _shape.Select.Contains("free")) result["free"].Should().Be(_model[id]["free"], _because);

                    for (var i = _random.Next(3); i > 0; i--) this.Change(rows, id);
                }

                this.NextExpected(start, position).Should().Be(start.Count, "no row may be missing in {0}", _because);
                db.Commit().Should().BeTrue();
            }

            private int NextExpected(List<int> start, int position)
            {
                do position++;
                while (position < start.Count && (_gone.Contains(start[position]) || !_shape.Matches(_model[start[position]])));
                return position;
            }

            private void Change(ILiteCollection<BsonDocument> rows, int current)
            {
                var other = _model.Keys.OrderBy(x => x).ElementAt(_random.Next(_model.Count));

                switch (_random.Next(9))
                {
                    case 0: this.Delete(rows, current); break;
                    case 1:
                    case 2: this.Delete(rows, other); break;
                    case 3: this.Insert(rows, _nextId++); break;
                    case 4: this.Insert(rows, -_nextId++); break;
                    case 5: // another document under the same id
                        this.Delete(rows, other);
                        this.Insert(rows, other);
                        break;
                    case 6: this.Update(rows, other); break;
                    case 7: if (_model.ContainsKey(current)) this.Update(rows, current); break;
                    case 8:
                        var low = _random.Next(15);
                        rows.DeleteMany("n = @0 AND free < 50", low);
                        foreach (var row in _model.Values.Where(x => x["n"] == low && x["free"] < 50).ToList()) this.Forget(row["_id"]);
                        break;
                }
                if (_model.Count < 10) for (var i = 0; i < 10; i++) this.Insert(rows, _nextId++);
            }

            private void Delete(ILiteCollection<BsonDocument> rows, int id)
            {
                rows.Delete(id).Should().Be(_model.ContainsKey(id), _because);
                this.Forget(id);
            }

            private void Forget(int id)
            {
                _model.Remove(id);
                _gone.Add(id);
            }

            private void Insert(ILiteCollection<BsonDocument> rows, int id) => rows.Insert(this.Create(id));

            private void Update(ILiteCollection<BsonDocument> rows, int id) => rows.Update(this.Create(id)).Should().BeTrue(_because);

            private BsonDocument Create(int id)
            {
                var code = new byte[16];
                _random.NextBytes(code);
                var document = new BsonDocument
                {
                    ["_id"] = id,
                    ["n"] = _random.Next(15),
                    ["code"] = new Guid(code),
                    ["name"] = (_random.Next(2) == 0 ? "a" : "b") + new string('x', _random.Next(5)),
                    ["tags"] = new BsonArray(Enumerable.Range(0, _random.Next(4)).Select(_ => new BsonValue(_random.Next(9)))),
                    ["free"] = _random.Next(100),
                    ["other"] = new BsonDocument { ["$id"] = _random.Next(7), ["$ref"] = "others" },
                    ["payload"] = new string((char)('a' + _random.Next(3)), _random.Next(8) == 0 ? 9000 : _random.Next(300)),
                };
                _model[id] = document;
                return document;
            }

            private void AssertStored(ILiteCollection<BsonDocument> rows)
            {
                rows.FindAll().ToDictionary(x => x["_id"].AsInt32, x => x.ToString())
                    .Should().Equal(_model.OrderBy(x => x.Key).ToDictionary(x => x.Key, x => x.Value.ToString()), _because);

                // every index holds exactly the rows of the model
                for (var n = 0; n < 15; n++)
                    rows.Find(BsonExpression.Create("n = @0", n)).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(_model.Values.Where(x => x["n"] == n).Select(x => x["_id"].AsInt32), _because);
                for (var tag = 0; tag < 9; tag++)
                    rows.Find(BsonExpression.Create("$.tags[*] ANY = @0", tag)).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(_model.Values.Where(x => x["tags"].AsArray.Contains(tag)).Select(x => x["_id"].AsInt32), _because);
                foreach (var name in _model.Values.Select(x => x["name"]).Distinct())
                    rows.Find(BsonExpression.Create("name = @0", name)).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(_model.Values.Where(x => x["name"] == name).Select(x => x["_id"].AsInt32), _because);
                foreach (var row in _model.Values) rows.FindOne("code = @0", row["code"])["_id"].Should().Be(row["_id"], _because);
            }
        }
    }
}
