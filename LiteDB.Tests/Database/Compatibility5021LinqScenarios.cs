using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using LiteDB;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// What LINQ finds with captured values and closed sub-expressions, for mappers with registered converters.
    /// See <see cref="StorageScenarios5021"/> for how the expected text is made.
    /// </summary>
    public static class LinqScenarios5021
    {
        public interface IAmount { decimal Value { get; } }

        public sealed class Amount : IAmount
        {
            public decimal Value { get; set; }
        }

        public enum Level { Low = 1, High = 2 }

        public sealed class Row
        {
            public int Id { get; set; }
            public string Text { get; set; }
            public bool Flag { get; set; }
            public int Number { get; set; }
        }

        public static readonly string[] Mappers =
        {
            "default", "int converter", "long converter", "string converter", "Guid converter", "DateTime converter",
            "enum converter", "class converter", "interface converter", "byte[] converter", "list converter", "EnumAsInteger"
        };

        public static List<string> Documents(string mapperName)
        {
            var mapper = CreateMapper(mapperName);
            var lines = new List<string>();
            using (var db = new LiteDatabase(new MemoryStream(), mapper))
            {
                var guid = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);
                var date = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                var bytes = new byte[] { 1, 2, 3 };
                var level = Level.High;
                var amount = new Amount { Value = 12.5m };
                var hasAmount = mapperName == "class converter" || mapperName == "interface converter";
                var number = 7;
                var large = 8L;
                var text = "text";
                var numbers = new List<int> { 7, 9 };

                var rows = db.GetCollection("rows");
                rows.Insert(new BsonDocument
                {
                    ["_id"] = 1,
                    ["int"] = mapper.Serialize(typeof(int), number),
                    ["long"] = mapper.Serialize(typeof(long), large),
                    ["string"] = mapper.Serialize(typeof(string), text),
                    ["guid"] = mapper.Serialize(typeof(Guid), guid),
                    ["date"] = mapper.Serialize(typeof(DateTime), date),
                    ["bytes"] = mapper.Serialize(typeof(byte[]), bytes),
                    ["enum"] = mapper.Serialize(typeof(Level), level),
                    ["amount"] = hasAmount ? mapper.Serialize(typeof(IAmount), amount) : BsonValue.Null,
                    ["list"] = mapper.Serialize(typeof(List<int>), numbers)
                });
                rows.Insert(new BsonDocument
                {
                    ["_id"] = 2, ["int"] = 7, ["long"] = 8L, ["string"] = "text", ["guid"] = guid, ["date"] = date,
                    ["bytes"] = bytes, ["enum"] = "High", ["amount"] = 12.5m, ["list"] = new BsonArray { 7, 9 }
                });
                rows.Insert(new BsonDocument { ["_id"] = 3 });

                void Line(string name, Func<IEnumerable<BsonDocument>> read) => lines.Add(name + ": " +
                    Describe(() => string.Join(" ", read().Select(x => x["_id"].AsInt32).OrderBy(x => x))));

                var mixed = new List<object> { number, large, guid, date, bytes, level, "text" };
                var levels = new List<Level> { level };
                var guids = new[] { guid };
                var amounts = new List<IAmount> { amount };
                var holder = new { Guid = guid, Number = number };

                Line("int", () => rows.Find(x => x["int"].AsInt32 == number));
                Line("int again", () => rows.Find(x => x["int"].AsInt32 == number));
                Line("int >=", () => rows.Find(x => x["int"].AsInt32 >= number));
                Line("int computed", () => rows.Find(x => x["int"].AsInt32 == Math.Abs(number)));
                Line("long", () => rows.Find(x => x["long"].AsInt64 == large));
                Line("string", () => rows.Find(x => x["string"].AsString == text));
                Line("guid", () => rows.Find(x => x["guid"].AsGuid == guid));
                Line("guid != ", () => rows.Find(x => x["guid"].AsGuid != guid));
                Line("guid of a captured object", () => rows.Find(x => x["guid"].AsGuid == holder.Guid));
                Line("date", () => rows.Find(x => x["date"].AsDateTime == date));
                Line("object value", () => rows.Find(x => x["guid"].Equals((object)guid)));
                Line("enum in list", () => rows.Find(x => mixed.Contains(x["enum"])));
                Line("int in list", () => rows.Find(x => mixed.Contains(x["int"])));
                Line("guid in list", () => rows.Find(x => mixed.Contains(x["guid"])));
                Line("date in list", () => rows.Find(x => mixed.Contains(x["date"])));
                Line("bytes in list", () => rows.Find(x => mixed.Contains(x["bytes"])));
                Line("int in typed list", () => rows.Find(x => numbers.Contains(x["int"].AsInt32)));
                Line("guid in typed array", () => rows.Find(x => Enumerable.Contains(guids, x["guid"].AsGuid)));
                Line("enum in typed list", () => rows.Find(x => levels.Cast<object>().ToList().Contains(x["enum"])));
                if (hasAmount)
                {
                    Line("amount", () => rows.Find(x => x["amount"].Equals((object)amount)));
                    Line("amount in list of its interface", () => rows.Find(x => ((IEnumerable<object>)amounts).Contains(x["amount"])));
                }

                lines.Add("max int: " + Describe(() => rows.Max(x => x["_id"].AsInt32)));
                lines.Add("select: " + Describe(() => string.Join(" ", rows.Query().Select(x => x["string"].AsString).ToEnumerable())));
                lines.Add("delete: " + Describe(() => rows.DeleteMany(x => x["guid"].AsGuid == guid)));
            }

            return lines;
        }

        private static bool IsEven(int value) => value % 2 == 0;

        private static string Text(bool value) => value.ToString();

        // Closed sub-expressions: evaluated by LiteDB, once per query, before the query runs.
        public static List<string> ClosedExpressions()
        {
            var lines = new List<string>();
            using (var db = new LiteDatabase(new MemoryStream(), new BsonMapper()))
            {
                var rows = db.GetCollection<Row>("rows");
                rows.Insert(new Row { Id = 1, Text = "True", Flag = true, Number = 3 });
                rows.Insert(new Row { Id = 2, Text = "False", Flag = false, Number = 4 });

                var first = new[] { 1, 2, 3 };
                var second = new[] { 1, 2, 3 };
                var names = new List<string> { "a", "True" };
                int? none = null;
                object nothing = null;
                var number = 3;
                var runs = 0;
                Func<int> count = () => ++runs;

                void Line(string name, Func<IEnumerable<Row>> read)
                {
                    // Three times: translated, then with the evaluator the cache compiles on its first hit, then with it again.
                    for (var i = 0; i < 3; i++)
                        lines.Add(name + ": " + Describe(() => string.Join(" ", read().Select(x => x.Id).OrderBy(x => x))));
                }

                Line("array SequenceEqual", () => rows.Find(x => x.Flag == first.SequenceEqual(second)));
                Line("array Contains in a call", () => rows.Find(x => x.Text == Text(first.Contains(number))));
                Line("array IndexOf", () => rows.Find(x => x.Number == Array.IndexOf(first, 3) + 1));
                Line("static call", () => rows.Find(x => x.Flag == IsEven(number + 1)));
                Line("list index", () => rows.Find(x => x.Text == names[1]));
                Line("coalesce", () => rows.Find(x => x.Number == (none ?? number)));
                Line("conditional", () => rows.Find(x => x.Number == (number > 2 ? 3 : 4)));
                Line("LINQ to objects", () => rows.Find(x => x.Number == first.Where(y => y > 1).Max()));
                Line("new object", () => rows.Find(x => x.Text == new string('T', 1) + "rue"));
                Line("captured lambda", () => rows.Find(x => x.Number >= count()));
                Line("failing call", () => rows.Find(x => x.Text == nothing.ToString()));
                lines.Add("captured lambda ran: " + runs);
            }

            return lines;
        }

        private static string Describe(Func<object> read)
        {
            try { return Convert.ToString(read(), CultureInfo.InvariantCulture); }
            catch (Exception error)
            {
                var cause = error;
                while (cause.InnerException != null) cause = cause.InnerException;
                return "THROWS " + cause.GetType().Name;
            }
        }

        private static BsonMapper CreateMapper(string name)
        {
            var mapper = new BsonMapper();
            switch (name)
            {
                case "default": break;
                case "int converter": mapper.RegisterType<int>(x => "i" + x, x => int.Parse(x.AsString.Substring(1), CultureInfo.InvariantCulture)); break;
                case "long converter": mapper.RegisterType<long>(x => "l" + x, x => long.Parse(x.AsString.Substring(1), CultureInfo.InvariantCulture)); break;
                case "string converter": mapper.RegisterType<string>(x => "s:" + x, x => x.AsString.Substring(2)); break;
                case "Guid converter": mapper.RegisterType<Guid>(x => x.ToString("N"), x => Guid.Parse(x.AsString)); break;
                case "DateTime converter": mapper.RegisterType<DateTime>(x => x.Ticks, x => new DateTime(x.AsInt64, DateTimeKind.Utc)); break;
                case "enum converter": mapper.RegisterType<Level>(x => "level " + (int)x, x => (Level)int.Parse(x.AsString.Substring(6), CultureInfo.InvariantCulture)); break;
                case "class converter": mapper.RegisterType<Amount>(x => x.Value, x => new Amount { Value = x.AsDecimal }); break;
                case "interface converter": mapper.RegisterType<IAmount>(x => x.Value, x => new Amount { Value = x.AsDecimal }); break;
                case "byte[] converter": mapper.RegisterType<byte[]>(x => Convert.ToBase64String(x), x => Convert.FromBase64String(x.AsString)); break;
                case "list converter": mapper.RegisterType<List<int>>(x => string.Join(",", x), x => x.AsString.Split(',').Select(int.Parse).ToList()); break;
                case "EnumAsInteger": mapper.EnumAsInteger = true; break;
                default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
            }

            return mapper;
        }
    }
}
