using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Engine;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// An entity with a nested one and a list of nested ones. Its map has the form the generator emits; LiteDB.AotTests
    /// compares the emitted one. The setter of a name reports to <see cref="OnSet"/> before it assigns.
    /// </summary>
    public sealed class NestedOrder
    {
        [ThreadStatic] internal static Action<string> OnSet;

        public sealed class Address
        {
            private string _city;
            public string City { get => _city; set { OnSet?.Invoke(value); _city = value; } }
            public string Street { get; set; }
        }

        public sealed class Line
        {
            private string _sku;
            public string Sku { get => _sku; set { OnSet?.Invoke(value); _sku = value; } }
            public int Quantity { get; set; }
            public List<Line> Parts { get; set; }
        }

        public int Id { get; set; }
        public Address Home { get; set; }
        public List<Line> Lines { get; set; }
        public int[] Numbers { get; set; }

        internal static readonly string[][] Fields =
        {
            new[] { "_id", "Home", "Lines", "Numbers" },
            new[] { "City", "Street" },
            new[] { "Sku", "Quantity", "Parts" }
        };

        internal static readonly int[][] Nested = { new[] { 0, 1, 2, 0 }, new[] { 0, 0 }, new[] { 0, 0, 2 } };

        internal static NestedOrder Create(int id, int lines) => new NestedOrder
        {
            Id = id,
            Home = new Address { City = "city " + (100 + id % 100), Street = "street 1" },
            Lines = Enumerable.Range(10, lines).Select(number => new Line { Sku = "sku " + number, Quantity = number }).ToList(),
            Numbers = Enumerable.Range(id, lines).ToArray()
        };

        internal string Describe() => $"{Id}|{Home?.City}/{Home?.Street}|{Describe(Lines)}|{(Numbers == null ? "null" : string.Join(",", Numbers))}";

        private static string Describe(List<Line> lines) => lines == null ? "null"
            : "[" + string.Join(";", lines.Select(line => line == null ? "null" : $"{line.Sku}*{line.Quantity}{Describe(line.Parts)}")) + "]";

        private static BsonDocument Serialize(NestedOrder order, GeneratedExecutionOptions options)
        {
            var document = new BsonDocument { ["_id"] = order.Id };
            if (order.Home != null) document["Home"] = SerializeAddress(order.Home, options);
            if (order.Lines != null) document["Lines"] = SerializeLines(order.Lines);
            if (order.Numbers != null) document["Numbers"] = new BsonArray(order.Numbers.Select(number => new BsonValue(number)));
            return document;
        }

        private static BsonDocument SerializeAddress(Address address, GeneratedExecutionOptions options) =>
            new BsonDocument { ["City"] = address.City, ["Street"] = address.Street };

        private static BsonArray SerializeLines(List<Line> lines) => new BsonArray(lines.Select(line =>
        {
            var document = new BsonDocument { ["Sku"] = line.Sku, ["Quantity"] = line.Quantity };
            if (line.Parts != null) document["Parts"] = SerializeLines(line.Parts);
            return document;
        }));

        private static NestedOrder Deserialize(BsonDocument document, GeneratedExecutionOptions options)
        {
            var id = document["_id"].AsInt32;
            var home = document["Home"].IsNull ? null : DeserializeAddress(document["Home"].AsDocument, options);
            var lines = document["Lines"].IsNull ? null : DeserializeLines(document["Lines"].AsArray);
            var numbers = document["Numbers"].IsNull ? null : document["Numbers"].AsArray.Select(number => number.AsInt32).ToArray();
            return new NestedOrder { Id = id, Home = home, Lines = lines, Numbers = numbers };
        }

        internal static Address DeserializeAddress(BsonDocument document, GeneratedExecutionOptions options)
        {
            string city = document["City"].AsString, street = document["Street"].AsString;
            return new Address { City = city, Street = street };
        }

        private static List<Line> DeserializeLines(BsonArray items)
        {
            var lines = new List<Line>(items.Count);
            foreach (var item in items)
            {
                var quantity = item["Quantity"].AsInt32;
                var parts = item["Parts"].IsNull ? null : DeserializeLines(item["Parts"].AsArray);
                lines.Add(new Line { Sku = item["Sku"].AsString, Quantity = quantity, Parts = parts });
            }
            return lines;
        }

        private static NestedOrder Read(GeneratedDocumentReader reader, GeneratedExecutionOptions options)
        {
            var id = reader.ReadInt32(0);
            var home = reader.HasValue(1) ? ReadAddress(reader, reader.ReadDocument(1)) : null;
            var lines = reader.HasValue(2) ? ReadLines(reader, 2) : null;
            int[] numbers = null;
            if (reader.HasValue(3))
            {
                var item = reader.ReadItems(3, out var count);
                numbers = new int[count];
                for (var i = 0; i < count; i++)
                {
                    if (i > 0) item = reader.NextItem(item);
                    numbers[i] = reader.ReadInt32(item);
                }
            }
            return new NestedOrder { Id = id, Home = home, Lines = lines, Numbers = numbers };
        }

        private static Address ReadAddress(GeneratedDocumentReader reader, int first)
        {
            string city = reader.ReadString(first), street = reader.ReadString(first + 1);
            return new Address { City = city, Street = street };
        }

        private static List<Line> ReadLines(GeneratedDocumentReader reader, int field)
        {
            var item = reader.ReadItems(field, out var count);
            var lines = new List<Line>(count);
            for (var i = 0; i < count; i++)
            {
                if (i > 0) item = reader.NextItem(item);
                var first = reader.ReadDocument(item);
                var quantity = reader.ReadInt32(first + 1);
                var parts = reader.HasValue(first + 2) ? ReadLines(reader, first + 2) : null;
                lines.Add(new Line { Sku = reader.ReadString(first), Quantity = quantity, Parts = parts });
            }
            return lines;
        }

        /// <summary>A mapper whose map reads stored values directly, or only documents.</summary>
        internal static BsonMapper Mapper(bool direct, Func<GeneratedDocumentReader, GeneratedExecutionOptions, NestedOrder> read = null)
        {
            var mapper = new BsonMapper();
            mapper.RegisterGeneratedEntityMapper(Entity(typeof(NestedOrder)));
            mapper.RegisterGeneratedExecutionMap(direct
                ? new GeneratedEntityMap<NestedOrder>(Serialize, Deserialize, Fields, Nested, read ?? Read)
                : new GeneratedEntityMap<NestedOrder>(Serialize, Deserialize));
            return mapper;
        }

        internal static EntityMapper Entity(Type type)
        {
            var entity = new EntityMapper(type);
            foreach (var property in type.GetProperties())
            {
                entity.Members.Add(new MemberMapper
                {
                    FieldName = property.Name == nameof(Id) ? "_id" : property.Name, MemberName = property.Name,
                    DataType = property.PropertyType, UnderlyingType = property.PropertyType
                });
            }
            return entity;
        }

        internal static GeneratedEntityMap<Address> AddressMap(string prefix = "") => new GeneratedEntityMap<Address>(SerializeAddress, (document, options) =>
        {
            var address = DeserializeAddress(document, options);
            address.City = prefix + address.City;
            return address;
        });

        /// <summary>A database over an engine, with a map that reads directly or one that only reads documents.</summary>
        internal static LiteDatabase Connect(LiteEngine engine, bool direct) => new LiteDatabase(engine, Mapper(direct), disposeOnClose: false);

        internal static LiteEngine Open(CompactStorageMode mode, int rows, int lines)
        {
            var engine = new LiteEngine(new EngineSettings { Filename = ":memory:", CompactStorage = mode });
            using var db = Connect(engine, direct: true);
            db.GetGeneratedCollection<NestedOrder>("orders").Insert(Enumerable.Range(1, rows).Select(id => Create(id, lines)));
            return engine;
        }
    }
}
