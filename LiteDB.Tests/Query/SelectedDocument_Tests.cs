using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// A query wraps a selected value that is not a document in one. In the hands of the caller that is a document like
    /// any other, however it got there: the mapper must not take the value out of it.
    /// </summary>
    public class SelectedDocument_Tests
    {
        public class Row
        {
            public string Name { get; set; }
            public float[] Embedding { get; set; }
        }

        private static readonly Dictionary<string, Func<ILiteDatabase, IEnumerable<BsonDocument>>> Ways = new()
        {
            ["ToList"] = db => db.GetCollection("rows").Query().Select("Name").ToList(),
            ["ToArray"] = db => db.GetCollection("rows").Query().Select("Name").ToArray(),
            ["ToEnumerable"] = db => db.GetCollection("rows").Query().Select("Name").ToEnumerable(),
            ["First"] = db => new[] { db.GetCollection("rows").Query().Select("Name").First() },
            ["FirstOrDefault"] = db => new[] { db.GetCollection("rows").Query().Select("Name").FirstOrDefault() },
            ["Single"] = db => new[] { db.GetCollection("rows").Query().Select("Name").Single() },
            ["SingleOrDefault"] = db => new[] { db.GetCollection("rows").Query().Select("Name").SingleOrDefault() },
            ["ToDocuments"] = db => db.GetCollection("rows").Query().Select("Name").ToDocuments(),
            ["ExecuteReader"] = db => Read(db.GetCollection("rows").Query().Select("Name").ExecuteReader()),
            ["typed collection"] = db => db.GetCollection<Row>("rows").Query().Select("Name").ToList(),
            ["typed collection, documents"] = db => db.GetCollection<Row>("rows").Query().Select(row => row.Name).ToDocuments(),
            ["typed collection, reader"] = db => Read(db.GetCollection<Row>("rows").Query().Select(row => row.Name).ExecuteReader()),
            ["group"] = db => db.GetCollection("rows").Query().GroupBy("Name").Select("{ Name: @key }").ToList(),
            ["group, value"] = db => db.GetCollection("rows").Query().Select("MAX(*.Name)").ToList().Select(Rename),
            ["SQL"] = db => Read(db.Execute("SELECT Name FROM rows")),
            ["Into"] = db =>
            {
                db.GetCollection("rows").Query().Select("Name").Into("copies");
                return db.GetCollection("copies").FindAll();
            },
            ["vector scores"] = db => db.GetCollection("rows").Query().Select("Name").WhereNearWithScore("Embedding", new[] { 1f, 0f }, 10).Select(result => result.Document)
        };

        public static IEnumerable<object[]> Names => Ways.Keys.Select(name => new object[] { name });

        private static IEnumerable<BsonDocument> Read(IBsonDataReader reader)
        {
            using (reader) return reader.ToEnumerable().Select(value => value.AsDocument).ToList();
        }

        private static BsonDocument Rename(BsonDocument document)
        {
            document["Name"] = document[document.Keys.First()];
            return document;
        }

        private static LiteDatabase Open()
        {
            var db = new LiteDatabase(new MemoryStream(), new BsonMapper());
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["Name"] = "bob", ["Embedding"] = new BsonVector(new[] { 1f, 0f }) });
            return db;
        }

        [Theory]
        [MemberData(nameof(Names))]
        public void Selected_document_maps_like_any_other(string way)
        {
            using var db = Open();
            Check(db, Ways[way](db).ToList());
        }

        [Fact]
        public void Selected_document_of_a_transaction_handle_maps_like_any_other()
        {
            using var db = Open();
            using var transaction = db.BeginTransaction();
            var rows = transaction.GetCollection("rows");
            Check(db, rows.Query().Select("Name").ToList());
            Check(db, new List<BsonDocument> { rows.Query().Select("Name").First() });
            Check(db, Read(rows.Query().Select("Name").ExecuteReader()).ToList());
        }

        /// <summary>The typed queries themselves still get the value.</summary>
        [Fact]
        public void Typed_projection_gives_the_value()
        {
            using var db = Open();
            var rows = db.GetCollection<Row>("rows").Query();
            rows.Select(row => row.Name).Single().Should().Be("bob");
            rows.Select(row => row.Embedding).Single().Should().Equal(1f, 0f);
            rows.Select(row => new Row { Name = row.Name }).Single().Name.Should().Be("bob");
        }

        /// <summary>An application can see every row of a typed query here. What it keeps is an ordinary document afterwards.</summary>
        private class KeepingMapper : BsonMapper
        {
            public List<BsonDocument> Rows { get; } = new List<BsonDocument>();

            public override T ToObject<T>(BsonDocument doc)
            {
                this.Rows.Add(doc);
                return base.ToObject<T>(doc);
            }
        }

        [Fact]
        public void Row_that_an_override_of_the_mapper_keeps_maps_like_any_other()
        {
            using var db = new LiteDatabase(new MemoryStream(), new KeepingMapper());
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["Name"] = "bob" });
            db.GetCollection<Row>("rows").Query().Select(row => new Row { Name = row.Name }).Single().Name.Should().Be("bob");
            db.GetCollection<Row>("rows").Query().Select(row => (object)row.Name).Single().Should().Be("bob");
            var kept = ((KeepingMapper)db.Mapper).Rows;
            kept.Should().HaveCount(2);
            Check(db, new List<BsonDocument> { kept[1] });
        }

        private static void Check(LiteDatabase db, List<BsonDocument> documents)
        {
            documents.Should().ContainSingle();
            db.Mapper.ToObject<Row>(documents[0]).Name.Should().Be("bob");
            ((Row)db.Mapper.ToObject(typeof(Row), documents[0])).Name.Should().Be("bob");
            db.Mapper.Deserialize<Row>(documents[0]).Name.Should().Be("bob");
        }
    }
}
