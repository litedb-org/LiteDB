using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>Direct reads of entities that hold other entities, and the public members generated code uses for them.</summary>
    public class GeneratedNestedRead_Tests : IDisposable
    {
        private const int Rows = 30;

        public void Dispose() => NestedOrder.OnSet = null;

        private static ILiteCollection<NestedOrder> Orders(LiteDatabase db) => db.GetGeneratedCollection<NestedOrder>("orders");

        [Theory]
        [InlineData(CompactStorageMode.Legacy)]
        [InlineData(CompactStorageMode.Compact)]
        public void Nested_entities_are_read_without_documents(CompactStorageMode mode)
        {
            using var engine = NestedOrder.Open(mode, Rows, 3);
            string[] Read(bool direct)
            {
                using var db = NestedOrder.Connect(engine, direct);
                // The rows of one query share their slots: long and short, with and without nested values.
                var orders = Orders(db);
                orders.Upsert(new NestedOrder { Id = 5 });
                orders.Upsert(new NestedOrder { Id = 6, Lines = new List<NestedOrder.Line>(), Numbers = new int[0] });
                orders.Upsert(new NestedOrder { Id = 7, Lines = new List<NestedOrder.Line> { new NestedOrder.Line { Sku = "outer", Parts = NestedOrder.Create(1, 40).Lines } } });
                BorrowedQueryDiagnostics.Reset();
                var result = orders.FindAll().Concat(orders.Find("Home.City = 'city 103'")).Concat(orders.Query().OrderBy("Home.City").ToList()).Select(order => order.Describe()).ToArray();
                if (direct) BorrowedQueryDiagnostics.DocumentsMaterialized.Should().Be(0);
                return result;
            }

            Read(true).Should().Equal(Read(false)).And.HaveCount(2 * Rows + 1);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Nested_setter_can_use_the_query_that_is_creating_the_entity(bool direct)
        {
            using var engine = NestedOrder.Open(CompactStorageMode.Compact, Rows, 3);
            using var db = NestedOrder.Connect(engine, direct);
            var orders = Orders(db);
            var expected = orders.FindAll().Select(order => order.Describe()).ToArray();

            var others = new List<string>();
            var nested = false;
            NestedOrder.OnSet = _ =>
            {
                if (nested) return;
                nested = true;
                others.Add(orders.FindById(others.Count % Rows + 1).Describe());
                nested = false;
            };
            var actual = orders.FindAll().Select(order => order.Describe()).ToArray();
            NestedOrder.OnSet = null;

            actual.Should().Equal(expected);
            others.Should().HaveCount(4 * Rows).And.Equal(Enumerable.Range(0, 4 * Rows).Select(i => expected[i % Rows]));

            var failure = new LiteException(LiteException.INVALID_DATAFILE_STATE, "looks like damage");
            NestedOrder.OnSet = value => { if (value == "sku 11") throw failure; };
            orders.Invoking(c => c.FindById(3)).Should().Throw<LiteException>().Which.Should().BeSameAs(failure);
            NestedOrder.OnSet = null;
            orders.FindById(3).Describe().Should().Be(expected[2]);
        }

        [Fact]
        public void Values_of_another_kind_are_refused()
        {
            void Refused<TException>(BsonValue home, Func<GeneratedDocumentReader, object> read) where TException : Exception
            {
                var mapper = NestedOrder.Mapper(true, (reader, _) => { read(reader); return new NestedOrder(); });
                using var db = new LiteDatabase(new System.IO.MemoryStream(), mapper);
                db.GetCollection("orders").Insert(new BsonDocument { ["_id"] = 1, ["Home"] = home, ["Numbers"] = new BsonArray { new BsonDocument() } });
                Orders(db).Invoking(orders => orders.FindById(1)).Should().Throw<TException>();
            }

            var document = new BsonDocument { ["City"] = "x" };
            foreach (var value in new BsonValue[] { 5, "text", new BsonArray { 1 }, BsonValue.Null, BsonValue.MinValue }) Refused<InvalidCastException>(value, reader => reader.ReadDocument(1));
            foreach (var value in new BsonValue[] { 5, "text", document, BsonValue.Null }) Refused<InvalidCastException>(value, reader => reader.ReadItems(1, out _));
            Refused<InvalidCastException>(document, reader => reader.ReadDocument(2)); // a missing field
            Refused<InvalidOperationException>(document, reader => reader.ReadValue(1)); // its other fields were not kept
            Refused<InvalidOperationException>(document, reader => reader.ReadDocument(reader.ReadItems(3, out _))); // an entity the map does not describe
            Refused<ArgumentOutOfRangeException>(document, reader => reader.ReadString(-1));
            Refused<ArgumentOutOfRangeException>(document, reader => reader.NextItem(1000));
        }

        [Fact]
        public void Reader_is_refused_outside_the_read_method()
        {
            GeneratedDocumentReader kept = null;
            using var db = new LiteDatabase(new System.IO.MemoryStream(), NestedOrder.Mapper(true, (reader, _) => { kept = reader; return new NestedOrder(); }));
            Orders(db).Insert(NestedOrder.Create(1, 1));
            Orders(db).FindById(1).Should().NotBeNull();
            foreach (var use in new Action[] { () => kept.ReadDocument(1), () => kept.ReadItems(2, out _), () => kept.NextItem(2) })
                use.Should().Throw<InvalidOperationException>();
        }

        [Fact]
        public void Constructor_and_registration_refuse_missing_arguments()
        {
            GeneratedEntityMap<NestedOrder> Map(string[][] entities, int[][] nested, Func<GeneratedDocumentReader, GeneratedExecutionOptions, NestedOrder> read) =>
                new GeneratedEntityMap<NestedOrder>((_, __) => null, (_, __) => null, entities, nested, read);

            FluentActions.Invoking(() => Map(null, NestedOrder.Nested, (_, __) => null)).Should().Throw<ArgumentNullException>().WithParameterName("entities");
            FluentActions.Invoking(() => Map(NestedOrder.Fields, null, (_, __) => null)).Should().Throw<ArgumentNullException>().WithParameterName("nested");
            FluentActions.Invoking(() => Map(NestedOrder.Fields, NestedOrder.Nested, null)).Should().Throw<ArgumentNullException>().WithParameterName("read");

            var mapper = new BsonMapper();
            var entity = NestedOrder.Entity(typeof(NestedOrder.Address));
            mapper.Invoking(m => m.RegisterGeneratedNestedMap(null, NestedOrder.AddressMap())).Should().Throw<ArgumentNullException>().WithParameterName("entity");
            mapper.Invoking(m => m.RegisterGeneratedNestedMap<NestedOrder.Address>(entity, null)).Should().Throw<ArgumentNullException>().WithParameterName("map");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Registered_nested_entity_can_be_queried_and_selected(bool clone)
        {
            var mapper = NestedOrder.Mapper(true);
            using (var db = new LiteDatabase(new System.IO.MemoryStream(), mapper))
            {
                Orders(db).Invoking(orders => orders.Count(order => order.Home.City == "x")).Should().Throw<InvalidOperationException>("nothing describes the nested entity");
            }

            var entity = NestedOrder.Entity(typeof(NestedOrder.Address));
            mapper.RegisterGeneratedNestedMap(entity, NestedOrder.AddressMap("first "));
            mapper.RegisterGeneratedNestedMap(entity, NestedOrder.AddressMap("second "));
            if (clone) mapper = mapper.Clone();
            using (var db = new LiteDatabase(new System.IO.MemoryStream(), mapper))
            {
                var orders = Orders(db);
                orders.Insert(NestedOrder.Create(3, 0));
                orders.Count(order => order.Home.City == "city 103").Should().Be(1);
                orders.Query().Select(order => order.Home).Single().City.Should().Be("first city 103");
                db.Invoking(d => d.GetGeneratedCollection<NestedOrder.Address>("addresses")).Should().Throw<InvalidOperationException>("it is not a collection of its own");
            }
        }
    }
}
