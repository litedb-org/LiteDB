using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using LiteDB;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// A data file with stored files for each converter that changes the form of a file record. The released 5.0.21
    /// writes it (scripts/generate-5021-mapper-corpus.py) and Compatibility5021_Tests reads it with this build.
    /// </summary>
    public static class FileScenarios5021
    {
        public static readonly string[] Mappers = { "date_as_text", "date_as_ticks", "text_encoded" };

        public static BsonMapper CreateMapper(string name)
        {
            var mapper = new BsonMapper();

            switch (name)
            {
                case "date_as_text":
                    mapper.RegisterType<DateTime>(x => x.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
                        x => DateTime.Parse(x.AsString, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
                    break;
                case "date_as_ticks":
                    mapper.RegisterType<DateTime>(x => x.ToUniversalTime().Ticks, x => new DateTime(x.AsInt64, DateTimeKind.Utc));
                    break;
                case "text_encoded":
                    mapper.RegisterType<string>(x => "ENC(" + x + ")", x => x.AsString.Substring(4, x.AsString.Length - 5));
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(name));
            }

            return mapper;
        }

        public static ILiteStorage<string> Open(LiteDatabase db, string mapper) => db.GetStorage<string>(mapper, mapper + "_chunks");

        // more than one chunk
        public static byte[] Content(string mapper) =>
            Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("content of " + mapper + "\n", 12000)));

        public static void Write(string filename)
        {
            foreach (var mapper in Mappers)
            {
                using (var db = new LiteDatabase(filename, CreateMapper(mapper)))
                {
                    Open(db, mapper).Upload("docs/private", "private.txt", new MemoryStream(Content(mapper)), new BsonDocument { ["owner"] = "ada" });
                }
            }
        }
    }
}
