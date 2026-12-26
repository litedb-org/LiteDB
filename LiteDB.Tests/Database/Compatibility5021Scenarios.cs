using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LiteDB;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// All scenarios by name, for scripts/generate-5021-mapper-corpus.py and for Compatibility5021_Tests.
    /// </summary>
    public static class MapperScenarios5021
    {
        public static IEnumerable<KeyValuePair<string, Func<List<string>>>> All()
        {
            foreach (var mapper in StorageScenarios5021.Mappers)
            foreach (var id in StorageScenarios5021.Ids)
                yield return Section($"storage / {mapper} / {id}", () => StorageScenarios5021.Run(mapper, id));

            foreach (var mapper in LinqScenarios5021.Mappers)
                yield return Section($"documents / {mapper}", () => LinqScenarios5021.Documents(mapper));

            yield return Section("closed expressions", LinqScenarios5021.ClosedExpressions);
        }

        private static KeyValuePair<string, Func<List<string>>> Section(string name, Func<List<string>> run) =>
            new KeyValuePair<string, Func<List<string>>>(name, run);
    }

    /// <summary>
    /// What file storage writes, reads and finds for every way to configure a mapper, as text. The same source runs
    /// against the released 5.0.21 (scripts/generate-5021-mapper-corpus.py), which wrote the expected text, and
    /// against this build (Compatibility5021_Tests), so it uses only the public API that both have.
    /// </summary>
    public static class StorageScenarios5021
    {
        private static readonly DateTime _uploaded = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        public sealed class FileKey
        {
            public int Tenant { get; set; }
            public string Name { get; set; }
        }

        public enum FileKind { Small = 1, Large = 2 }

        public static readonly string[] Ids = { "string", "int", "long", "guid", "objectid", "enum", "class" };

        public static readonly string[] Mappers =
        {
            "default", "string converter", "DateTime converter", "long converter", "int converter", "Guid converter",
            "BsonDocument converter", "file converter", "class id converter", "OnDeserialization", "ResolveFieldName",
            "UseLowerCaseDelimiter", "ResolveMember rename", "ResolveMember ignore", "ResolveMember serializer",
            "Entity Field", "Entity Ignore", "Entity Ctor", "SerializeNullValues", "keep blank strings", "EnumAsInteger",
            "IncludeFields", "IncludeNonPublic", "overridden ToDocument", "overridden GetTypeMembers"
        };

        public static List<string> Run(string mapper, string id)
        {
            switch (id)
            {
                case "string": return Run(mapper, " b/one ", "two", x => x.Id == " b/one ", (Holder<string> h) => x => x.Id == h.Value);
                case "int": return Run(mapper, 1, 2, x => x.Id == 1, (Holder<int> h) => x => x.Id == h.Value);
                case "long": return Run(mapper, 1L, 2L, x => x.Id == 1L, (Holder<long> h) => x => x.Id == h.Value);
                case "guid": return Run(mapper, new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11), new Guid(2, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
                    x => x.Id != Guid.Empty, (Holder<Guid> h) => x => x.Id == h.Value);
                case "objectid": return Run(mapper, new ObjectId("5f0000000000000000000001"), new ObjectId("5f0000000000000000000002"),
                    x => x.Id != ObjectId.Empty, (Holder<ObjectId> h) => x => x.Id == h.Value);
                case "enum": return Run(mapper, FileKind.Small, FileKind.Large, x => x.Id == FileKind.Small, (Holder<FileKind> h) => x => x.Id == h.Value);
                case "class": return Run(mapper, new FileKey { Tenant = 1, Name = "A" }, new FileKey { Tenant = 2, Name = "B" },
                    x => x.Id.Tenant == 1, (Holder<FileKey> h) => x => x.Id == h.Value);
                default: throw new ArgumentOutOfRangeException(nameof(id));
            }
        }

        public sealed class Holder<T>
        {
            public T Value;
        }

        private static List<string> Run<T>(string mapperName, T first, T second, Expression<Func<LiteFileInfo<T>, bool>> constant,
            Func<Holder<T>, Expression<Func<LiteFileInfo<T>, bool>>> captured)
        {
            var lines = new List<string>();
            var events = new List<string>();

            void Line(string name, Func<object> read)
            {
                string result;
                try { result = Convert.ToString(read(), CultureInfo.InvariantCulture); }
                catch (Exception error) { result = "THROWS " + error.GetType().Name; }
                lines.Add(name + ": " + result);
            }

            LiteDatabase db;
            ILiteStorage<T> storage;
            try
            {
                db = new LiteDatabase(new MemoryStream(), CreateMapper<T>(mapperName, events));
                storage = typeof(T) == typeof(string) ? (ILiteStorage<T>)db.FileStorage : db.GetStorage<T>();
            }
            catch (Exception error)
            {
                return new List<string> { "open: THROWS " + error.GetType().Name };
            }

            using (db)
            {
                var records = db.GetCollection("_files");
                string Ids(IEnumerable<LiteFileInfo<T>> files) => string.Join(" ", files.Select(x => x.Filename ?? "null").OrderBy(x => x, StringComparer.Ordinal));

                Line("upload", () => Describe(storage.Upload(first, "a b.txt", Content("hello"), new BsonDocument { ["kind"] = " text ", ["size"] = 5 })));
                Line("upload without metadata", () => storage.Upload(second, " second.unknown ", Content("second!")).Length);

                // The upload time differs between runs: give both records a fixed one, in the form they were written in.
                foreach (var record in Stored(db))
                {
                    lines.Add("fields: " + string.Join(" ", record.Keys.Select(x => x + "=" + record[x].Type)));
                    foreach (var field in new[] { "uploadDate", "UploadDate" }.Where(record.ContainsKey))
                        record[field] = record[field].IsDateTime ? new BsonValue(_uploaded) : record[field].IsString ? new BsonValue(Text(_uploaded)) : record[field];
                    records.Update(record);
                }

                // Reads both records with the mapper and writes them again.
                Line("rewrite", () => storage.SetMetadata(first, new BsonDocument { ["kind"] = " image " }) + " " + storage.SetMetadata(second, null));
                foreach (var record in Stored(db)) lines.Add("stored: " + Hash(record) + " " + JsonSerializer.Serialize(record));

                events.Clear();
                Line("FindById", () => Describe(storage.FindById(first)));
                if (events.Count > 0) lines.Add("events: " + string.Join(" ", events));
                Line("FindById absent metadata", () => Describe(storage.FindById(second)));
                Line("FindAll", () => Ids(storage.FindAll()));
                Line("Exists", () => storage.Exists(first));
                Line("OpenRead", () => new StreamReader(storage.OpenRead(first)).ReadToEnd());

                var holder = new Holder<T> { Value = first };
                var length = 5L;
                var name = "a b.txt";
                var date = _uploaded;
                var kinds = new List<string> { " image ", "other" };
                Line("Id == constant", () => Ids(storage.Find(constant)));
                Line("Id == captured", () => Ids(storage.Find(captured(holder))));
                Line("Id == captured again", () => Ids(storage.Find(captured(holder))));
                Line("Filename", () => Ids(storage.Find(x => x.Filename == name)));
                Line("Filename.StartsWith", () => Ids(storage.Find(x => x.Filename.StartsWith("a"))));
                Line("MimeType", () => Ids(storage.Find(x => x.MimeType == "text/plain")));
                Line("Length", () => Ids(storage.Find(x => x.Length == length)));
                Line("Length > ", () => Ids(storage.Find(x => x.Length > length)));
                Line("Chunks", () => Ids(storage.Find(x => x.Chunks == 1)));
                Line("UploadDate", () => Ids(storage.Find(x => x.UploadDate == date)));
                Line("UploadDate.Year", () => Ids(storage.Find(x => x.UploadDate.Year == 2020)));
                Line("Metadata", () => Ids(storage.Find(x => x.Metadata["kind"] == " image ")));
                Line("Metadata in list", () => Ids(storage.Find(x => kinds.Contains(x.Metadata["kind"].AsString))));
                Line("text query", () => Ids(storage.Find("length = 5")));

                Line("OpenWrite", () =>
                {
                    using (var stream = storage.OpenWrite(first, "c.png")) stream.Write(new byte[] { 1, 2 }, 0, 2);
                    var file = storage.FindById(first);
                    return file.Filename + " " + file.MimeType + " " + file.Length;
                });
                Line("Delete", () => storage.Delete(first) + " files=" + records.Count() + " chunks=" + db.GetCollection("_chunks").Count());
            }

            return lines;
        }

        // Through SQL, because a BsonDocument collection applies the converters of the mapper as well.
        private static BsonDocument[] Stored(LiteDatabase db)
        {
            using (var reader = db.Execute("SELECT $ FROM _files")) return reader.ToEnumerable().Select(x => x.AsDocument).ToArray();
        }

        private static MemoryStream Content(string text) => new MemoryStream(Encoding.UTF8.GetBytes(text));

        private static string Text(DateTime value) => value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

        private static string Describe<T>(LiteFileInfo<T> file)
        {
            if (file == null) return "null";

            var id = file.Id is FileKey key ? key.Tenant + "/" + key.Name : Convert.ToString(file.Id, CultureInfo.InvariantCulture);
            var date = file.UploadDate.ToUniversalTime() == _uploaded ? "fixed" : "other";

            return $"[{id}] [{file.Filename ?? "null"}] [{file.MimeType ?? "null"}] {file.Length} {file.Chunks} {date} " +
                (file.Metadata == null ? "null" : JsonSerializer.Serialize(file.Metadata));
        }

        private static string Hash(BsonDocument document)
        {
            using (var algorithm = SHA256.Create())
                return BitConverter.ToString(algorithm.ComputeHash(BsonSerializer.Serialize(document)), 0, 8).Replace("-", "");
        }

        private static BsonMapper CreateMapper<T>(string name, List<string> events)
        {
            var mapper = new BsonMapper();
            switch (name)
            {
                case "default": break;
                case "string converter": mapper.RegisterType<string>(x => "s:" + x, x => x.AsString.Substring(2)); break;
                case "DateTime converter": mapper.RegisterType<DateTime>(x => Text(x), x => DateTime.Parse(x.AsString, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)); break;
                case "long converter": mapper.RegisterType<long>(x => "l" + x, x => long.Parse(x.AsString.Substring(1), CultureInfo.InvariantCulture)); break;
                case "int converter": mapper.RegisterType<int>(x => (long)x + 100, x => (int)x.AsInt64 - 100); break;
                case "Guid converter": mapper.RegisterType<Guid>(x => x.ToString("N"), x => Guid.Parse(x.AsString)); break;
                case "BsonDocument converter": mapper.RegisterType<BsonDocument>(x => new BsonDocument { ["wrapped"] = x }, x => new BsonDocument { ["read"] = x["kind"] }); break;
                case "file converter": mapper.RegisterType<LiteFileInfo<T>>(
                    x => new BsonDocument { ["_id"] = mapper.Serialize(typeof(T), x.Id), ["length"] = x.Length, ["metadata"] = x.Metadata },
                    x =>
                    {
                        // The setter is internal, so a converter outside of LiteDB has to use reflection.
                        var file = new LiteFileInfo<T> { Metadata = x["metadata"].AsDocument };
                        typeof(LiteFileInfo<T>).GetProperty("Id").SetValue(file, mapper.Deserialize(typeof(T), x["_id"]));
                        return file;
                    }); break;
                case "class id converter": mapper.RegisterType<FileKey>(x => x.Tenant + "/" + x.Name, x => new FileKey { Tenant = int.Parse(x.AsString.Split('/')[0]), Name = x.AsString.Split('/')[1] }); break;
                case "OnDeserialization":
                    mapper.OnDeserialization = (sender, type, value) =>
                    {
                        events.Add(type.Name);
                        return type == typeof(string) && value.IsString ? new BsonValue(value.AsString.ToUpperInvariant()) : null;
                    };
                    break;
                case "ResolveFieldName": mapper.ResolveFieldName = x => "f_" + x; break;
                case "UseLowerCaseDelimiter": mapper.UseLowerCaseDelimiter(); break;
                case "ResolveMember rename": mapper.ResolveMember = (type, member, map) => { if (member.Name == "Filename") map.FieldName = "name"; }; break;
                case "ResolveMember ignore": mapper.ResolveMember = (type, member, map) => { if (member.Name == "MimeType") map.FieldName = null; }; break;
                case "ResolveMember serializer":
                    mapper.ResolveMember = (type, member, map) =>
                    {
                        if (member.Name != "Filename") return;
                        map.Serialize = (value, _) => new BsonArray { new BsonValue((string)value) };
                        map.Deserialize = (value, _) => value.AsArray[0].AsString;
                    };
                    break;
                case "Entity Field": mapper.Entity<LiteFileInfo<T>>().Field(x => x.Filename, "name").Field(x => x.Metadata, "meta"); break;
                case "Entity Ignore": mapper.Entity<LiteFileInfo<T>>().Ignore(x => x.MimeType); break;
                case "Entity Ctor": mapper.Entity<LiteFileInfo<T>>().Ctor(x => new LiteFileInfo<T> { Metadata = new BsonDocument { ["created"] = x.Count } }); break;
                case "SerializeNullValues": mapper.SerializeNullValues = true; break;
                case "keep blank strings": mapper.TrimWhitespace = false; mapper.EmptyStringToNull = false; break;
                case "EnumAsInteger": mapper.EnumAsInteger = true; break;
                case "IncludeFields": mapper.IncludeFields = true; break;
                case "IncludeNonPublic": mapper.IncludeNonPublic = true; break;
                case "overridden ToDocument": return new OverridingMapper();
                case "overridden GetTypeMembers": return new SelectingMapper();
                default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
            }

            return mapper;
        }

        private sealed class OverridingMapper : BsonMapper
        {
            public override BsonDocument ToDocument(Type type, object entity)
            {
                var document = base.ToDocument(type, entity);
                document["extra"] = type.Name;
                return document;
            }

            public override BsonDocument ToDocument<T>(T entity) => this.ToDocument(typeof(T), entity);
        }

        private sealed class SelectingMapper : BsonMapper
        {
            protected override IEnumerable<MemberInfo> GetTypeMembers(Type type) =>
                base.GetTypeMembers(type).Where(x => x.Name != "MimeType").OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
        }
    }
}
