using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// What a loop that changes its own collection must not cost or break: memory, failures, other threads, views.
    /// </summary>
    public class Issue3195_Limits_Tests
    {
        private static ILiteCollection<BsonDocument> Fill(ILiteDatabase db, int count, int payload = 0)
        {
            var col = db.GetCollection("rows");
            col.Insert(Enumerable.Range(1, count).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i, ["payload"] = new string('x', payload) }));
            return col;
        }

        public enum View { NoTransaction, BeforeFirstWrite, AfterFirstWrite, ForUpdate }

        [Theory]
        [InlineData(View.NoTransaction, false)]
        [InlineData(View.NoTransaction, true)]
        [InlineData(View.BeforeFirstWrite, false)]
        [InlineData(View.BeforeFirstWrite, true)]
        [InlineData(View.AfterFirstWrite, false)]
        [InlineData(View.AfterFirstWrite, true)]
        [InlineData(View.ForUpdate, false)]
        [InlineData(View.ForUpdate, true)]
        public void Every_row_that_still_exists_is_returned_once_in_each_view(View view, bool sorted)
        {
            using var db = new LiteDatabase(":memory:");
            var col = Fill(db, 100);
            var seen = new List<int>();
            var left = new SortedSet<int>(Enumerable.Range(1, 100));

            if (view != View.NoTransaction) db.BeginTrans();
            if (view == View.AfterFirstWrite) col.Update(col.FindById(100));

            var query = col.Query();
            if (sorted) query.OrderBy("n + 0");
            if (view == View.ForUpdate) query.ForUpdate();

            foreach (var row in query.ToEnumerable())
            {
                var id = row["_id"].AsInt32;
                seen.Add(id);
                if (id % 3 != 0) continue;
                col.Delete(id + 1);
                left.Remove(id + 1);
                col.Insert(new BsonDocument { ["_id"] = 1000 + id, ["n"] = 0 });
            }
            if (view != View.NoTransaction) db.Commit();

            seen.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
            seen.Should().Contain(left).And.NotContain(x => x > 100);
            // only a view of its own transaction's changes can leave deleted rows out
            if (view == View.AfterFirstWrite || view == View.ForUpdate) seen.Should().Equal(left);
            col.Find("_id <= 100").Select(x => x["_id"].AsInt32).Should().Equal(left);
        }

        [Fact]
        public void Nested_loops_over_the_same_collection_each_return_their_rows()
        {
            using var db = new LiteDatabase(":memory:");
            var col = Fill(db, 30);
            var outer = new List<int>();
            var left = new SortedSet<int>(Enumerable.Range(1, 30));

            db.BeginTrans();
            col.Update(col.FindById(1));
            foreach (var row in col.FindAll())
            {
                var id = row["_id"].AsInt32;
                outer.Add(id);
                var expected = left.Where(x => x > id).Reverse().ToList();
                var inner = new List<int>();
                foreach (var next in col.Query().Where("_id > @0", id).OrderByDescending("_id").ToEnumerable())
                {
                    inner.Add(next["_id"]);
                    if (inner.Count != 2 || expected.Count < 3) continue;
                    // the next row of this loop, which the outer loop has not reached yet
                    col.Delete(expected[2]).Should().BeTrue();
                    left.Remove(expected[2]);
                }
                inner.Should().Equal(expected.Where(left.Contains));
            }
            db.Commit();

            outer.Should().Equal(left);
            outer.Count.Should().BeLessThan(20);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(10)]
        public void Vector_search_skips_deleted_rows_and_rows_moved_out_of_range(int? limit)
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            col.Insert(Enumerable.Range(1, 40).Select(i => new BsonDocument { ["_id"] = i, ["v"] = new BsonVector(new[] { (float)i, 0f }) }));
            col.EnsureIndex("v", "$.v", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(40));
            var query = col.Query().WhereNear("$.v", new[] { 0f, 0f }, 20);
            query.GetPlan()["index"]["name"].AsString.Should().Be("v");

            foreach (var row in (limit.HasValue ? query.Limit(limit.Value) : query).ToEnumerable())
            {
                seen.Add(row["_id"]);
                if (seen.Count > 1) continue;
                col.Delete(3);
                col.Insert(new BsonDocument { ["_id"] = 100, ["v"] = new BsonVector(new[] { 3f, 0f }) }); // takes the place of 3
                col.Update(new BsonDocument { ["_id"] = 5, ["v"] = new BsonVector(new[] { 500f, 0f }) });
                col.Update(new BsonDocument { ["_id"] = 6, ["v"] = new BsonVector(new[] { 1f, 0f }) });
                col.Update(new BsonDocument { ["_id"] = 7 });
                col.Update(new BsonDocument { ["_id"] = 8, ["v"] = BsonValue.Null });
            }
            db.Commit();

            seen.Should().Equal(Enumerable.Range(1, limit ?? 20).Except(new[] { 3, 5, 7, 8 }));
        }

        [Fact]
        public void Vector_target_changed_in_the_loop_does_not_change_the_open_result()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            col.Insert(Enumerable.Range(1, 10).Select(i => new BsonDocument { ["_id"] = i, ["v"] = new BsonVector(new[] { (float)i, 0f }) }));
            col.EnsureIndex("v", "$.v", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
            var target = new[] { 0f, 0f };
            var query = new Query { VectorField = "$.v", VectorTarget = target, VectorMaxDistance = 20 };
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(10));
            foreach (var row in col.Find(query))
            {
                seen.Add(row["_id"]);
                if (seen.Count > 1) continue;
                target[0] = 1000;
                foreach (var other in Enumerable.Range(1, 10).Where(x => x != seen[0])) col.Update(col.FindById(other));
            }
            db.Commit();

            seen.Should().BeEquivalentTo(Enumerable.Range(1, 10));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Key_only_rows_read_again_from_their_documents_are_equal(bool utc)
        {
            using var db = new LiteDatabase(":memory:") { UtcDate = utc };
            var col = db.GetCollection("rows");
            col.EnsureIndex("k");
            var date = new DateTime(2024, 7, 1, 12, 0, 0, DateTimeKind.Utc);
            col.Insert(Enumerable.Range(1, 40).Select(i =>
            {
                var row = new BsonDocument { ["_id"] = i };
                if (i % 4 == 0) row["k"] = date.AddHours(i);
                if (i % 4 == 1) row["k"] = "text" + i;
                if (i % 4 == 2) row["k"] = new BsonDocument { ["d"] = date.AddDays(i) };
                return row;
            }));

            foreach (var order in new[] { "k", "STRING(k)" })
            {
                ILiteQueryableResult<BsonDocument> Query() => col.Query().OrderBy(order).Select("{ k }");
                Query().GetPlan()["lookup"]["loader"].AsString.Should().Be("index");
                var expected = Query().ToEnumerable().Select(Describe).ToList();

                db.BeginTrans();
                col.Insert(new BsonDocument { ["_id"] = 1000 });
                col.Delete(1000);
                var actual = new List<string>();
                foreach (var row in Query().ToEnumerable())
                {
                    actual.Add(Describe(row));
                    if (actual.Count == 2) col.Insert(new BsonDocument { ["_id"] = 1001 });
                }
                db.Rollback();

                actual.Should().Equal(expected);
                actual.Should().Contain(x => x.EndsWith(utc ? "Utc" : "Local"));
            }

            // the text of a document does not show the kind of its dates
            string Describe(BsonDocument row)
            {
                var key = row["k"];
                var value = key.IsDocument ? key["d"] : key;
                return value.IsDateTime ? $"{row} {value.AsDateTime:O} {value.AsDateTime.Kind}" : row.ToString();
            }
        }

        [Fact]
        public void Result_closed_on_another_thread_waits_for_a_change_that_reads_it()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            engine.BeginTrans();
            var snapshot = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Write, "rows", false);
            using var reading = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var ended = false;

            IEnumerable<PageAddress> Source()
            {
                yield return new PageAddress(1, 0);
                reading.Set();
                resume.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                ended = true;
                yield return new PageAddress(2, 0);
            }

            var open = new OpenRows(snapshot, engine.GetMonitor().GetThreadTransaction(), Array.Empty<BsonExpression>(), Collation.Default);
            open.Open();
            using var rows = open.Follow(Source(), x => x, x => x, x => x, x => true, () => false).GetEnumerator();
            rows.MoveNext().Should().BeTrue();

            var endedAtClose = false;
            var closer = new Thread(() =>
            {
                reading.Wait(TimeSpan.FromSeconds(20));
                var release = new Timer(_ => resume.Set(), null, 200, Timeout.Infinite);
                open.Close();
                endedAtClose = ended;
                release.Dispose();
            });
            closer.Start();
            snapshot.BeforeDelete(new PageAddress(2, 0));
            closer.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();

            endedAtClose.Should().BeTrue("closing must wait until the change has read the rest");
            rows.MoveNext().Should().BeFalse("the only other row was deleted");
            engine.Rollback();
        }

        [Fact]
        public void Loop_left_early_leaves_no_query_behind()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var col = Fill(db, 50);

            db.BeginTrans();
            col.Update(col.FindById(1));
            foreach (var row in col.FindAll()) { col.Delete(20); break; }
            foreach (var row in col.Query().OrderBy("n + 0").ToEnumerable()) break;
            col.Query().GroupBy("n").Select("{ n: @key }").First();
            col.Exists("n > 3").Should().BeTrue();
            col.DeleteMany("n > 40").Should().Be(10);

            var snapshot = engine.GetMonitor().GetThreadTransaction().Snapshots.Single();
            snapshot.OpenRowsCount.Should().Be(0);
            db.Commit().Should().BeTrue();
            col.Count().Should().Be(39);
        }
    }
}
