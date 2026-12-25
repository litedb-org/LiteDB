using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    // Which filters an index serves, and which text defines it.
    public partial class Issue3192_Tests
    {
        [Theory]
        [InlineData("COUNT(MAP($.Tags => @))", "COUNT(MAP($.Tags[*] => @))")]
        [InlineData("COUNT(MAP($.Tags[*] => @))", "COUNT(MAP($.Tags => @))")]
        public void A_computed_index_serves_only_the_expression_it_holds(string indexed, string other)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.InsertBulk(Documents());
            rows.EnsureIndex("counts", indexed);

            foreach (var text in new[] { indexed, other })
            {
                for (var n = 0; n < 3; n++)
                {
                    var filter = $"{text} = {n}";
                    var expected = Ids(x => (text.Contains("[*]") ? Explicit(x) : Implicit(x)).Count() == n);
                    IndexOf(rows.Query().Where(filter)).Should().Be(text == indexed ? "counts" : "_id", filter);
                    rows.Find(filter).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(expected, filter);
                }

                var either = $"{indexed} = 1 OR {other} = 0";
                rows.Find(either).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(
                    rows.FindAll().ToArray().Where(x => BsonExpression.Create(either).ExecuteScalar(x).AsBoolean).Select(x => x["_id"].AsInt32));
                IndexOf(rows.Query().OrderBy(text)).Should().Be(text == indexed ? "counts" : "_id");
                rows.Query().OrderBy(text).ToEnumerable()
                    .Select(x => (text.Contains("[*]") ? Explicit(x) : Implicit(x)).Count()).Should().BeInAscendingOrder(text);
            }
        }

        [Fact]
        public void Either_form_beside_the_other_finds_its_rows_with_an_index_on_one()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.InsertBulk(Documents());
            rows.EnsureIndex("items", "COUNT(MAP($.Tags[*] => @))");
            var expected = Ids(x => Implicit(x).Count() == 1 || Explicit(x).Count() == 5);

            foreach (var filter in new[]
            {
                "COUNT(MAP($.Tags => @)) = 1 OR COUNT(MAP($.Tags[*] => @)) = 5",
                "COUNT(MAP($.Tags[*] => @)) = 5 OR COUNT(MAP($.Tags => @)) = 1"
            })
                rows.Find(filter).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(expected, filter);
        }

        [Theory]
        [InlineData("$.Items[@.Tags[*] ALL > 1].v", "$.Items[@.Tags ALL > 1].v", "1")]
        [InlineData("MAP($.Items[*] => @.Tags[*] ALL > 1)", "MAP($.Items[*] => @.Tags ALL > 1)", "true")]
        public void An_index_with_another_condition_inside_is_not_used(string indexed, string other, string value)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            foreach (var (id, tags) in new[] { (1, (BsonValue)0), (2, new BsonArray { 5 }) })
                rows.Insert(new BsonDocument { ["_id"] = id, ["Items"] = new BsonArray { new BsonDocument { ["Tags"] = tags, ["v"] = 1 } } });
            rows.EnsureIndex("items", indexed);

            rows.Find($"{indexed} ANY = {value}").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2 });
            rows.Find($"{other} ANY = {value}").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 2 });
            IndexOf(rows.Query().Where($"{indexed} ANY = {value}")).Should().Be("items");

            // An index on the other condition holds its keys and serves it.
            rows.EnsureIndex("other", other).Should().BeTrue();
            IndexOf(rows.Query().Where($"{other} ANY = {value}")).Should().Be("other");
            rows.Find($"{other} ANY = {value}").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 2 });
        }

        [Fact]
        public void Array_filters_still_use_the_index_on_the_items()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>("rows");
            rows.InsertBulk(Enumerable.Range(1, 50).Select(i => new Row { Id = i, Tags = new List<int> { i, i + 1 } }));
            rows.EnsureIndex("tags", x => x.Tags);

            IndexOf(rows.Query().Where("$.Tags ANY = 7")).Should().Be("tags");
            IndexOf(rows.Query().Where("$.Tags[*] ANY = 7")).Should().Be("tags");
            IndexOf(rows.Query().Where(x => x.Tags.Contains(7))).Should().Be("tags");
            IndexOf(rows.Query().Where(x => x.Tags.Any(t => t == 7))).Should().Be("tags");
            var linq = new BsonMapper().GetExpression<Row, bool>(x => x.Tags.AsEnumerable().Any(t => t == 7));
            IndexOf(rows.Query().Where(linq)).Should().Be("tags");
            IndexOf(rows.Query().Where(Query.And(linq, "_id > 0"))).Should().Be("tags");
            rows.Count(x => x.Tags.Contains(7)).Should().Be(2);
            rows.Count("$.Tags ANY = 7").Should().Be(2);
            rows.Count("$.Tags[*] ANY = 7").Should().Be(2);
        }

        [Theory]
        [InlineData("MAP($.Items => @.Name)", true)]
        [InlineData("MAP($.Items[*] => @.Name)", false)]
        [InlineData("(MAP($.Items => @.Name))", true)]
        public void An_index_on_items_serves_both_forms_and_survives_an_include(string indexed, bool holdsSingleItem)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 0, ["Items"] = new BsonDocument { ["Name"] = "none" } });
            rows.InsertBulk(Enumerable.Range(1, 50).Select(i => new BsonDocument
                { ["_id"] = i, ["Items"] = new BsonArray { new BsonDocument { ["Name"] = "n" + i } } }));
            rows.EnsureIndex("names", indexed);
            rows.Insert(new BsonDocument { ["_id"] = 100, ["Items"] = new BsonDocument { ["Name"] = "none" } });

            db.Execute("SELECT expression FROM $indexes WHERE name = 'names'").ToEnumerable().Single()["expression"].AsString
                .Should().Be(BsonExpression.Create(indexed).ExactSource);
            // The first keys and those of later writes come from the same text.
            foreach (var form in new[] { "$.Items", "$.Items[*]" })
            {
                var map = $"MAP({form} => @.Name)";
                if (indexed[0] == '(') map = "(" + map + ")";
                rows.Count(map + " ANY = 'none'").Should().Be(holdsSingleItem && form == "$.Items" ? 2 : 0);
                rows.Count(map + " ANY != 'n7'").Should().Be(holdsSingleItem && form == "$.Items" ? 51 : 49);
                var filter = map + " ANY = 'n7'";
                IndexOf(rows.Query().Where(filter)).Should().Be("names", filter);
                rows.Query().Where(filter).GetPlan().ContainsKey("filters").Should().Be(holdsSingleItem && form == "$.Items[*]",
                    "the predicate is evaluated again only where the index holds more");
                IndexOf(rows.Query().Include("$.Customer").Where(filter)).Should().Be("names", filter);
                rows.Count(filter).Should().Be(1);
            }
        }

        [Fact]
        public void Subtracting_a_negative_number_keeps_it_in_the_stored_text()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.InsertBulk(Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i, ["a"] = i }));
            rows.EnsureIndex("next", "$.a - -1").Should().BeTrue();
            rows.Insert(new BsonDocument { ["_id"] = 4, ["a"] = 4 });

            foreach (var (value, id) in new[] { (3, 2), (5, 4) })
            {
                IndexOf(rows.Query().Where($"$.a - -1 = {value}")).Should().Be("next");
                rows.Find($"$.a - -1 = {value}").Single()["_id"].AsInt32.Should().Be(id);
                rows.Find(Query.And($"$.a - -1 = {value}", "_id > 0")).Single()["_id"].AsInt32.Should().Be(id);
            }
        }

        [Fact]
        public void An_index_on_the_value_or_its_items_is_preferred_to_one_on_items_only()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.InsertBulk(Documents());
            rows.EnsureIndex("aitems", "$.Tags[*]");
            rows.EnsureIndex("values", "ITEMS($.Tags)");

            IndexOf(rows.Query().Where("$.Tags ANY = 5")).Should().Be("values");
            rows.Find("$.Tags ANY = 5").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Ids(x => Implicit(x).Any(v => v == 5)));
            IndexOf(rows.Query().Where("$.Tags[*] ANY = 5")).Should().Be("aitems");
        }

        [Fact]
        public void A_linq_index_on_items_serves_linq_and_text()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Order>("rows");
            rows.InsertBulk(Enumerable.Range(1, 50).Select(i => new Order { Id = i, Lines = new[] { new Line { Name = "n" + i, Price = i } } }));
            rows.EnsureIndex("names", x => x.Lines.Select(l => l.Name)).Should().BeTrue();
            rows.EnsureIndex("names", x => x.Lines.Select(l => l.Name)).Should().BeFalse();

            var stored = db.Execute("SELECT name, expression FROM $indexes").ToEnumerable()
                .ToDictionary(x => x["name"].AsString, x => x["expression"].AsString);
            stored["names"].Should().Be("MAP($.Lines=>@.Name)");
            foreach (var query in new[]
            {
                rows.Query().Where(x => x.Lines.Select(l => l.Name).Contains("n7")),
                rows.Query().Where("$.Lines[*].Name ANY = 'n7'")
            })
            {
                IndexOf(query).Should().Be("names");
                query.ToEnumerable().Single().Id.Should().Be(7);
            }

            // Neither bytes nor a missing collection are an array.
            rows.EnsureIndex("bytes", x => x.Bytes.Select(b => b)).Should().BeTrue();
            rows.Insert(new Order { Id = 60, Bytes = new byte[] { 5, 7 } });
            var bytes = rows.Query().Where(x => x.Bytes.Select(b => b).Contains((byte)5));
            IndexOf(bytes).Should().Be("bytes");
            bytes.ToEnumerable().Single().Id.Should().Be(60);
            rows.Find(x => x.Lines.Select(l => l.Name).Contains(null)).Single().Id.Should().Be(60);
        }

        [Theory]
        [InlineData("MAP($.a => @.b)", "MAP($.a[*] => @.b) ALL = 9")]
        [InlineData("MAP($.a => @.b)", "MAP($.a[*] => @.b) ANY < $.k")]
        [InlineData("MAP($.a => COUNT(MAP(@.b[*] => @)))", "MAP($.a[*] => COUNT(MAP(@.b => @))) ANY = 1")]
        [InlineData("MAP($.a[*] => COUNT(MAP(@.b => @)))", "MAP($.a[*] => COUNT(MAP(@.b[*] => @))) ANY = 0")]
        [InlineData("MAP($.a[*] => COUNT(MAP(@.b[*] => @)))", "MAP($.a => COUNT(MAP(@.b => @))) ANY = 1")]
        [InlineData("MAP($.a => @.c)", "MAP($.a[*] => @.b) ANY = 5")]
        [InlineData("MAP($.a => @.b)", "MAP($.a[*] => @.b) ANY = 5")]
        public void A_query_on_array_items_or_a_nested_condition_finds_the_rows_of_a_scan(string indexed, string filter)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("one", indexed);
            rows.Insert(new BsonDocument { ["_id"] = 1, ["k"] = 9, ["a"] = new BsonArray { new BsonDocument { ["b"] = 5 } } });
            rows.Insert(new BsonDocument { ["_id"] = 2, ["k"] = 9, ["a"] = new BsonArray() });
            rows.Insert(new BsonDocument { ["_id"] = 4, ["k"] = 9, ["a"] = new BsonArray { new BsonDocument { ["b"] = new BsonArray { 5 } } } });
            rows.Insert(new BsonDocument { ["_id"] = 3, ["k"] = 9, ["a"] = new BsonDocument { ["b"] = 5 } });

            var scan = rows.FindAll().Where(x => BsonExpression.Create(filter).ExecuteScalar(x).AsBoolean).Select(x => x["_id"].AsInt32).ToArray();
            rows.Find(filter).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(scan);
        }

        [Fact]
        public void An_index_on_items_orders_by_either_form()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Order>("rows");
            rows.InsertBulk(new[] { 7, 3, 5 }.Select(i => new Order { Id = i, Lines = new[] { new Line { Price = i }, new Line { Price = i + 10 } } }));
            rows.EnsureIndex("prices", x => x.Lines.Select(l => l.Price)).Should().BeTrue();

            foreach (var form in new[] { "MAP($.Lines => @.Price)", "MAP($.Lines[*] => @.Price)" })
            {
                rows.Query().OrderBy(form).ToEnumerable().Select(x => x.Id).Should().Equal(3, 5, 7);
                rows.Query().OrderByDescending(form).ToEnumerable().Select(x => x.Id).Should().Equal(7, 5, 3);
                rows.Query().Where(form + " ANY > 13").OrderBy(form).ToEnumerable().Select(x => x.Id).Should().Equal(5, 7);
            }
        }

        [Theory]
        [InlineData("items", "values")]
        [InlineData("values", "items")]
        public void Ordering_prefers_the_index_on_the_written_form(string first, string second)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["T"] = new BsonArray { new BsonDocument { ["x"] = 1 } } });
            rows.Insert(new BsonDocument { ["_id"] = 2, ["T"] = new BsonDocument { ["x"] = 2 } });
            rows.Insert(new BsonDocument { ["_id"] = 3, ["T"] = new BsonArray { new BsonDocument { ["x"] = 3 } } });
            var texts = new Dictionary<string, string> { ["items"] = "MAP($.T[*] => @.x)", ["values"] = "MAP($.T => @.x)" };
            int[] Ordered(string name) => rows.Query().OrderBy(texts[name]).ToEnumerable().Select(x => x["_id"].AsInt32).ToArray();
            rows.EnsureIndex(first, texts[first]).Should().BeTrue();
            rows.EnsureIndex(second, texts[second]).Should().BeTrue();

            Ordered("items").Should().Equal(1, 3);
            Ordered("values").Should().Equal(1, 2, 3);

            // An index that holds more returns more: a sequence is ordered by the keys of its index.
            rows.DropIndex("items");
            Ordered("items").Should().Equal(1, 2, 3);
        }

        [Fact]
        public void A_system_collection_has_no_index_to_order_by()
        {
            using var db = new LiteDatabase(":memory:");
            db.Execute("SELECT $ FROM $indexes ORDER BY $.x[*]").ToEnumerable().Should().BeEmpty();
        }

        [Fact]
        public void An_index_text_that_begins_the_other_one_is_compared_to_its_end()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("field", "$.a");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["a"] = new BsonArray { 1 } });
            rows.Count("$.a[*] ANY = 1").Should().Be(1);

            rows.EnsureIndex("condition", "$.a ANY = 1").Should().BeTrue();
            rows.EnsureIndex("condition", "$.a[*] ANY = 1").Should().BeFalse();
        }

        public class Order
        {
            public int Id { get; set; }
            public byte[] Bytes { get; set; }
            public Line[] Lines { get; set; }
        }

        public class Line
        {
            public string Name { get; set; }
            public int Price { get; set; }
        }

        [Fact]
        public void The_condition_inside_a_mapped_sequence_decides_its_stored_text()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["a"] = new BsonArray { new BsonDocument() } });
            rows.EnsureIndex("nested", "MAP($.a => COUNT(MAP(@.b => @)))");
            rows.EnsureIndex("grouped", "(MAP($.a => @.N))");

            var stored = db.Execute("SELECT name, expression FROM $indexes").ToEnumerable()
                .ToDictionary(x => x["name"].AsString, x => x["expression"].AsString);
            stored["nested"].Should().Be("MAP($.a=>COUNT(MAP(@.b=>@)))");
            stored["grouped"].Should().Be("(MAP($.a=>@.N))");
            IndexOf(rows.Query().Where("MAP($.a => COUNT(MAP(@.b => @))) ANY = 1")).Should().Be("nested");
            rows.Count("MAP($.a => COUNT(MAP(@.b => @))) ANY = 1").Should().Be(1);
        }
    }
}
