using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A loop over a query may change other rows of the same collection than the one it holds, also when the query
    /// reads the uncommitted changes of its own transaction.
    /// </summary>
    public class Issue3195_Tests
    {
        public static IEnumerable<object[]> Connections()
        {
            yield return new object[] { "direct" };
            yield return new object[] { "shared" };
            yield return new object[] { "encrypted" };
        }

        internal static ConnectionString Connect(string filename, string kind) => new ConnectionString
        {
            Filename = filename,
            Connection = kind == "shared" ? ConnectionType.Shared : ConnectionType.Direct,
            Password = kind == "encrypted" ? "secret" : null
        };

        [Theory]
        [MemberData(nameof(Connections))]
        public void Removing_duplicates_in_a_loop_keeps_one_of_each(string kind)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(Connect(file.Filename, kind)))
            {
                var col = db.GetCollection("users");
                var seen = new List<int>();

                db.BeginTrans();
                for (var i = 1; i <= 100; i++)
                    col.Insert(new BsonDocument { ["_id"] = i, ["email"] = "user" + (i + 1) / 2 });

                foreach (var user in col.FindAll())
                {
                    seen.Add(user["_id"]);
                    col.DeleteMany(LiteDB.Query.And(LiteDB.Query.EQ("email", user["email"]), LiteDB.Query.GT("_id", user["_id"])));
                }
                db.Commit();

                seen.Should().Equal(Enumerable.Range(0, 50).Select(i => 2 * i + 1));
            }

            if (kind != "encrypted")
                File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0, "nothing was damaged");

            using var reopened = new LiteDatabase(Connect(file.Filename, kind));
            reopened.GetCollection("users").FindAll().Select(x => x["_id"].AsInt32)
                .Should().Equal(Enumerable.Range(0, 50).Select(i => 2 * i + 1));
        }

        [Theory]
        [MemberData(nameof(Connections))]
        public void Row_that_takes_the_place_of_the_next_one_does_not_end_the_loop(string kind)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(Connect(file.Filename, kind)))
            {
                var col = db.GetCollection("users");
                var seen = new List<int>();

                db.BeginTrans();
                for (var i = 1; i <= 10; i++) col.Insert(new BsonDocument { ["_id"] = i });

                foreach (var user in col.FindAll())
                {
                    seen.Add(user["_id"]);
                    if (user["_id"] == 3)
                    {
                        col.Delete(4);
                        col.Insert(new BsonDocument { ["_id"] = 100 });
                    }
                }
                db.Commit();

                seen.Should().Equal(1, 2, 3, 5, 6, 7, 8, 9, 10);
            }

            using var reopened = new LiteDatabase(Connect(file.Filename, kind));
            reopened.GetCollection("users").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 2, 3, 5, 6, 7, 8, 9, 10, 100);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Loop_that_inserts_higher_ids_ends(bool forUpdate)
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            var seen = 0;

            db.BeginTrans();
            for (var i = 1; i <= 20; i++) col.Insert(new BsonDocument { ["_id"] = i });

            var query = forUpdate ? col.Query().ForUpdate() : col.Query();
            foreach (var row in query.ToEnumerable())
            {
                (++seen).Should().BeLessThan(100, "the loop must end");
                col.Insert(new BsonDocument { ["_id"] = 1000 + seen });
            }
            db.Commit();

            seen.Should().Be(20);
            col.Count().Should().Be(40);
        }

        [Fact]
        public async Task Insert_from_a_query_on_the_same_collection_ends()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            col.Insert(Enumerable.Range(1, 200).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i }));

            // it used to read its own inserts for ever: run it off-thread, so a hang fails instead of blocking the suite
            var copy = Task.Run(() => db.Execute("SELECT { n: n } INTO rows : int FROM rows").Current.AsInt32);
            (await Task.WhenAny(copy, Task.Delay(TimeSpan.FromSeconds(30)))).Should().BeSameAs(copy);
            (await copy).Should().Be(200);

            col.Count().Should().Be(400);
            col.Find("_id > 200").Select(x => x["n"].AsInt32).Should().Equal(Enumerable.Range(1, 200));
        }

        [Fact]
        public void Groups_are_those_of_the_start_of_the_loop()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");

            db.BeginTrans();
            for (var i = 0; i < 40; i++) col.Insert(new BsonDocument { ["_id"] = i, ["g"] = i / 4 });

            var groups = new List<string>();
            foreach (var group in db.Execute("SELECT { g: @key, ids: ARRAY(*._id) } FROM rows GROUP BY g").ToEnumerable())
            {
                groups.Add(group["ids"].ToString());
                var next = 4 * (group["g"].AsInt32 + 1);
                // half of the next group, and one row of the group after it
                col.DeleteMany("_id = @0 OR _id = @1 OR _id = @2", next, next + 1, next + 4);
                col.Insert(new BsonDocument { ["_id"] = 1000 + next, ["g"] = 99 });
            }
            db.Commit();

            groups.Should().Equal(Enumerable.Range(0, 10).Select(g => $"[{string.Join(",", Enumerable.Range(4 * g, 4))}]"));
        }

        [Fact]
        public void Index_dropped_inside_a_loop_over_it_does_not_end_the_loop()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            var seen = new List<int>();

            db.BeginTrans();
            col.EnsureIndex("n");
            for (var i = 0; i < 300; i++) col.Insert(new BsonDocument { ["_id"] = i, ["n"] = 300 - i });

            // the key alone answers this query
            col.Query().OrderBy("n").Select("n").GetPlan()["lookup"]["loader"].AsString.Should().Be("index");

            foreach (var row in col.Query().OrderBy("n").Select("n").ToEnumerable())
            {
                seen.Add(row["n"]);
                if (seen.Count == 3) col.DropIndex("n").Should().BeTrue();
                if (seen.Count == 4) col.EnsureIndex("again", "$.n").Should().BeTrue();
            }
            db.Commit();

            seen.Should().Equal(Enumerable.Range(1, 300));
        }

        [Fact]
        public void Rollback_inside_a_loop_ends_the_loop_with_an_error_and_keeps_the_engine_usable()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            col.Insert(Enumerable.Range(1, 50).Select(i => new BsonDocument { ["_id"] = i }));

            db.BeginTrans();
            col.Insert(new BsonDocument { ["_id"] = 51 });

            Action loop = () =>
            {
                foreach (var row in col.FindAll())
                {
                    if (row["_id"] == 5) col.Insert(new BsonDocument { ["_id"] = 1 }); // duplicate: ends the transaction
                    else col.Delete(row["_id"].AsInt32 + 20);
                }
            };

            loop.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            db.Rollback();
            col.Count().Should().Be(50);
            col.Insert(new BsonDocument { ["_id"] = 60 });
        }
    }
}
