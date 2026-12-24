using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A query that reads the write snapshot of its own transaction returns every document at most
    /// once, also when the consumer moves the returned document further along the scanned index.
    /// </summary>
    public class Issue3194_Tests
    {
        private const int Rows = 100;

        // query name, index the planner must use, documents the query matches
        public static IEnumerable<object[]> MovedQueries()
        {
            foreach (var consumer in Enum.GetValues(typeof(Consumer)))
            {
                yield return new[] { "price-range", "price", 100, consumer };
                yield return new[] { "price-open-range", "price", 100, consumer };
                yield return new[] { "price-order", "price", 100, consumer };
                yield return new[] { "price-window", "price", 60, consumer };
                yield return new[] { "price-in", "price", 5, consumer };
                yield return new[] { "price-ranges", "price", 87, consumer };
                yield return new[] { "price-not-equal", "price", 99, consumer };
                yield return new[] { "price-descending", "debt", 100, consumer };
                yield return new[] { "unique-order", "code", 100, consumer };
                yield return new[] { "name-like", "name", 100, consumer };
                yield return new[] { "computed", "next", 100, consumer };
                yield return new[] { "multikey", "tags", 100, consumer };
                yield return new[] { "include", "price", 100, consumer };
            }
        }

        [Theory]
        [MemberData(nameof(MovedQueries))]
        public void Documents_moved_along_the_scanned_index_are_changed_once(string name, string index, int matches, Consumer consumer)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = Seed(db);

            Query(rows, name).GetPlan()["index"]["name"].AsString.Should().Be(index);

            var returned = Consume(db, rows, Query(rows, name), consumer);

            returned.Should().HaveCount(matches).And.OnlyHaveUniqueItems();
            AssertChangedOnce(rows, returned);
        }

        [Fact]
        public void Raising_an_indexed_price_raises_each_product_once()
        {
            using var db = new LiteDatabase(":memory:");
            var products = db.GetCollection<Product>("products");
            products.EnsureIndex(x => x.Price);
            products.Insert(Enumerable.Range(1, Rows).Select(i => new Product { Id = i, Price = i }));

            products.Update(products.Find(x => x.Price <= 100).Select(p => { p.Price *= 1.1; return p; })).Should().Be(Rows);

            products.FindAll().Select(x => x.Price).Should().Equal(Enumerable.Range(1, Rows).Select(i => i * 1.1));
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void Loop_in_a_transaction_that_already_wrote_changes_each_document_once(ConnectionType connection)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Connection = connection }))
            {
                var rows = Seed(db);

                Consume(db, rows, Query(rows, "price-open-range"), Consumer.LoopAfterWrite).Should().HaveCount(Rows).And.OnlyHaveUniqueItems();
            }

            using var reopened = new LiteDatabase(file.Filename);
            AssertChangedOnce(reopened.GetCollection("rows"), Enumerable.Range(1, Rows));
        }

        [Fact]
        public void Loop_opened_before_the_first_write_keeps_its_fixed_view()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = Seed(db);
            var returned = new List<int>();

            db.BeginTrans();
            foreach (var row in Query(rows, "price-open-range").ToEnumerable()) rows.Update(Move(row, returned));
            db.Commit();

            returned.Should().Equal(Enumerable.Range(1, Rows));
            AssertChangedOnce(rows, returned);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Replacing_the_current_document_under_a_higher_id_ends(bool forUpdate)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = Seed(db);
            var returned = new List<int>();

            db.BeginTrans();
            rows.Update(rows.FindById(Rows)); // creates the write snapshot
            var query = rows.Query();
            if (forUpdate) query.ForUpdate();
            query.GetPlan()["index"]["name"].AsString.Should().Be("_id");

            foreach (var row in query.ToEnumerable())
            {
                CountReturned(row, returned);
                rows.Delete(row["_id"]).Should().BeTrue();
                row["_id"] = row["_id"].AsInt32 + 1000;
                rows.Insert(row);
            }
            db.Commit();

            // A replacement usually takes the address of the deleted document. One stored at another
            // address is a new document, which the scan may return too (as in 5.0.21).
            returned.Where(x => x <= Rows).Should().Equal(Enumerable.Range(1, Rows));
            rows.FindAll().Select(x => x["_id"].AsInt32 % 1000).Should().BeEquivalentTo(Enumerable.Range(1, Rows));
        }

        [Fact]
        public void Document_moved_to_a_later_group_is_not_grouped_again()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = Seed(db);
            var returned = new List<int>();
            var query = rows.Query().GroupBy("$.price").Select("{ ids: ARRAY(*._id) }");
            query.GetPlan()["index"]["name"].AsString.Should().Be("price");

            db.BeginTrans();
            rows.Update(rows.FindById(Rows));
            foreach (var group in query.ToEnumerable())
            {
                foreach (var id in group["ids"].AsArray) rows.Update(Move(rows.FindById(id), returned));
            }
            db.Commit();

            returned.Should().HaveCount(Rows).And.OnlyHaveUniqueItems();
            AssertChangedOnce(rows, returned);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(20)]
        public void Vector_search_returns_each_document_once_while_its_vector_moves(int? limit)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = Seed(db);
            rows.EnsureIndex("vector", "$.vector", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
            var returned = new List<int>();
            var near = rows.Query().WhereNear("$.vector", new[] { 0f, 0f }, 1000);
            near.GetPlan()["index"]["name"].AsString.Should().Be("vector");

            db.BeginTrans();
            rows.Update(rows.FindById(Rows));
            foreach (var row in (limit.HasValue ? near.Limit(limit.Value) : near).ToEnumerable())
            {
                row["vector"] = new BsonVector(new[] { row["_id"].AsInt32 + 500f, 0f });
                rows.Update(Move(row, returned)).Should().BeTrue();
            }
            db.Commit();

            returned.Should().HaveCount(limit ?? Rows).And.OnlyHaveUniqueItems();
            AssertChangedOnce(rows, returned);
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void Only_scans_of_a_write_snapshot_retain_document_addresses()
        {
            const int documents = 10000;
            const long perDocument = 16; // a retained address costs at least one 16-byte set entry
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(Enumerable.Range(1, documents).Select(i => new BsonDocument
            {
                ["_id"] = i, ["scalar"] = i, ["unique"] = i, ["multi"] = new BsonArray(i)
            }));
            rows.EnsureIndex("scalar", "$.scalar");
            rows.EnsureIndex("unique", "$.unique", true);
            rows.EnsureIndex("multi", "$.multi[*]");

            // The multikey scan reads the same number of nodes and always retains addresses.
            var multi = Scan("multi", "$.multi[*] ANY >= 1");
            var id = Scan("_id", "$._id >= 1");
            var scalar = Scan("scalar", "$.scalar >= 1");
            var unique = Scan("unique", "$.unique >= 1");
            id.Should().BeLessThan(multi - perDocument * documents);
            scalar.Should().BeLessThan(multi - perDocument * documents);
            unique.Should().BeLessThan(multi - perDocument * documents);

            db.BeginTrans();
            rows.Update(rows.FindById(1));
            Scan("_id", "$._id >= 1").Should().BeGreaterThan(id + perDocument * documents);
            Scan("scalar", "$.scalar >= 1").Should().BeGreaterThan(scalar + perDocument * documents);
            Scan("unique", "$.unique >= 1").Should().BeGreaterThan(unique + perDocument * documents);
            db.Rollback();

            long Scan(string index, string predicate)
            {
                rows.Query().Where(predicate).GetPlan()["index"]["name"].AsString.Should().Be(index);
                // the first runs warm the page cache and the compiled expressions
                return Enumerable.Range(0, 4).Min(_ => ThreadAllocation.Measure(() =>
                {
                    if (rows.Query().Where(predicate).Count() != documents) throw new InvalidOperationException("wrong count");
                }));
            }
        }
#endif

        public enum Consumer { Update, Upsert, LoopAfterWrite, LoopForUpdate }

        private static ILiteQueryable<BsonDocument> Query(ILiteCollection<BsonDocument> rows, string name)
        {
            var query = rows.Query();

            switch (name)
            {
                case "price-range": return query.Where("$.price <= 100");
                case "price-open-range": return query.Where("$.price >= 0");
                case "price-order": return query.OrderBy("$.price");
                case "price-window": query.OrderBy("$.price").Skip(5).Limit(60); return query;
                case "price-in": return query.Where("$.price IN [1, 8, 15, 22, 29]");
                case "price-ranges": return query.Where("($.price >= 1 AND $.price < 10) OR ($.price >= 12 AND $.price < 30) OR $.price > 40");
                case "price-not-equal": return query.Where("$.price != 50");
                case "price-descending": return query.Where("$.debt <= 0").OrderByDescending("$.debt");
                case "unique-order": return query.OrderBy("$.code");
                case "name-like": return query.Where("$.name LIKE 'a%'");
                case "computed": return query.Where("$.price + 1 >= 0");
                case "multikey": return query.Where("$.tags[*] ANY >= 1");
                case "include": return query.Include("$.owner").Where("$.price >= 0");
                default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
            }
        }

        private static List<int> Consume(LiteDatabase db, ILiteCollection<BsonDocument> rows, ILiteQueryable<BsonDocument> query, Consumer consumer)
        {
            var returned = new List<int>();

            switch (consumer)
            {
                case Consumer.Update:
                    rows.Update(query.ToEnumerable().Select(x => Move(x, returned))).Should().Be(returned.Count);
                    break;
                case Consumer.Upsert:
                    rows.Upsert(query.ToEnumerable().Select(x => Move(x, returned))).Should().Be(0, "nothing is inserted");
                    break;
                default:
                    db.BeginTrans().Should().BeTrue();
                    if (consumer == Consumer.LoopForUpdate) query.ForUpdate();
                    else rows.Update(rows.FindById(Rows)); // the query below gets this write snapshot
                    foreach (var row in query.ToEnumerable()) rows.Update(Move(row, returned)).Should().BeTrue();
                    db.Commit().Should().BeTrue();
                    break;
            }

            return returned;
        }

        // Moves every indexed key past the current position of the scan and counts the change.
        private static BsonDocument Move(BsonDocument row, List<int> returned)
        {
            CountReturned(row, returned);

            row["price"] = row["price"].AsInt32 + 7;
            row["debt"] = row["debt"].AsInt32 - 7;
            row["code"] = row["code"].AsInt32 + 1001;
            row["name"] = row["name"].AsString.Insert(1, "z");
            row["tags"] = new BsonArray(row["tags"].AsArray.Select(x => new BsonValue(x.AsInt32 + 7)));
            row["changes"] = row["changes"].AsInt32 + 1;
            return row;
        }

        private static void CountReturned(BsonDocument row, List<int> returned)
        {
            returned.Add(row["_id"].AsInt32);
            if (returned.Count > 2 * Rows) throw new InvalidOperationException("the scan returns moved documents again and does not end");
        }

        private static void AssertChangedOnce(ILiteCollection<BsonDocument> rows, IEnumerable<int> changed)
        {
            var ids = new HashSet<int>(changed);
            var stored = rows.FindAll().ToArray();

            stored.Should().HaveCount(Rows);
            foreach (var row in stored)
            {
                var id = row["_id"].AsInt32;
                var times = ids.Contains(id) ? 1 : 0;
                row["changes"].AsInt32.Should().Be(times);
                row["price"].AsInt32.Should().Be(id + 7 * times);
                row["code"].AsInt32.Should().Be(2 * id + 1001 * times);
            }

            // the secondary index holds exactly the stored keys
            rows.Query().OrderBy("$.price").ToArray().Select(x => x["price"].AsInt32)
                .Should().Equal(stored.Select(x => x["price"].AsInt32).OrderBy(x => x));
        }

        private static ILiteCollection<BsonDocument> Seed(LiteDatabase db)
        {
            db.GetCollection("owners").Insert(new BsonDocument { ["_id"] = 1, ["name"] = "owner" });
            var rows = db.GetCollection("rows");
            rows.Insert(Enumerable.Range(1, Rows).Select(i => new BsonDocument
            {
                ["_id"] = i, ["price"] = i, ["debt"] = -i, ["code"] = 2 * i, ["name"] = "a" + i.ToString("000"),
                ["tags"] = new BsonArray(i, i + 50), ["changes"] = 0, ["vector"] = new BsonVector(new[] { (float)i, 0f }),
                ["owner"] = new BsonDocument { ["$id"] = 1, ["$ref"] = "owners" }
            }));
            rows.EnsureIndex("price", "$.price");
            rows.EnsureIndex("debt", "$.debt");
            rows.EnsureIndex("code", "$.code", true);
            rows.EnsureIndex("name", "$.name");
            rows.EnsureIndex("next", "$.price + 1");
            rows.EnsureIndex("tags", "$.tags[*]");
            return rows;
        }

        public class Product
        {
            public int Id { get; set; }
            public double Price { get; set; }
        }
    }
}
