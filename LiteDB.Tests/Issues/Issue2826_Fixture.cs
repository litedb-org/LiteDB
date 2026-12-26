using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;

namespace LiteDB.Tests.Issues
{
    /// <summary>What is left of the corpus after reading a damaged v4 file</summary>
    internal sealed class Issue2826_Result
    {
        public readonly Dictionary<string, HashSet<int>> Found = Corpus.Collections.ToDictionary(x => x, x => new HashSet<int>());
        public string[] Errors;

        public List<string> Lost => Found
            .SelectMany(c => Enumerable.Range(0, Corpus.Count).Where(i => !c.Value.Contains(i)).Select(i => c.Key + "/" + i))
            .ToList();

        /// <summary>Accept only unchanged documents of the corpus, once, in their own collection.</summary>
        public void Add(string collection, BsonDocument doc)
        {
            var i = doc["sequence"].AsInt32;
            BsonSerializer.Serialize(doc).Should().Equal(BsonSerializer.Serialize(Corpus.Document(collection, i)), "{0}/{1} must be intact", collection, i);
            Found[collection].Add(i).Should().BeTrue("{0}/{1} must be returned once", collection, i);
        }
    }

    internal static class Issue2826_Fixture
    {
        /// <summary>Upgrade the way an application does it, and check everything that every upgrade must keep.</summary>
        public static Issue2826_Result Upgrade(V7Image image, ConnectionType connection = ConnectionType.Direct, byte[] bytes = null)
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "litedb-2826-" + Guid.NewGuid().ToString("n")));
            try
            {
                var path = Path.Combine(directory.FullName, "old.db");
                bytes = bytes ?? image.ToArray();
                File.WriteAllBytes(path, bytes);
                var settings = new ConnectionString { Filename = path, Password = image.Password, Upgrade = true, Connection = connection };

                var result = Open(settings);

                File.ReadAllBytes(Path.Combine(directory.FullName, "old-backup.db")).Should().Equal(bytes, "the source is kept byte for byte");
                directory.GetFiles().Select(x => x.Name).Where(x => x != "old.db-lock").Should().BeEquivalentTo("old.db", "old-backup.db");

                // the second open has nothing to upgrade
                var again = Open(settings);
                again.Lost.Should().Equal(result.Lost);
                again.Errors.Should().Equal(result.Errors);
                directory.GetFiles("*backup*").Should().HaveCount(1);

                return result;
            }
            finally
            {
                directory.Delete(true);
            }
        }

        private static Issue2826_Result Open(ConnectionString settings)
        {
            var result = new Issue2826_Result();
            using (var db = new LiteDatabase(settings))
            {
                foreach (var name in db.GetCollectionNames().Where(x => x != "_rebuild_errors"))
                {
                    var rows = db.GetCollection(name);
                    foreach (var doc in rows.FindAll().ToList()) result.Add(name, doc);
                    foreach (var i in result.Found[name].Where(x => x % 16 == 0))
                    {
                        rows.FindById(Corpus.Id(name, i))["sequence"].AsInt32.Should().Be(i);
                        rows.Find(Query.EQ("sequence", i)).Should().HaveCount(1);
                    }
                }
                result.Errors = db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).ToArray();
            }
            return result;
        }

        /// <summary>Read with the v7 reader only</summary>
        public static Issue2826_Result Read(V7Image image, byte[] bytes = null)
        {
            var errors = new List<FileReaderError>();
            var result = new Issue2826_Result();
            using (var stream = new MemoryStream(bytes ?? image.ToArray()))
            using (var reader = new FileReaderV7(new EngineSettings { DataStream = stream, Password = image.Password }, errors))
            {
                reader.Open();
                foreach (var name in reader.GetCollections())
                {
                    foreach (var doc in reader.GetDocuments(name)) result.Add(name, doc);
                    foreach (var _ in reader.GetIndexes(name)) { }
                }
            }
            result.Errors = errors.Select(x => x.Message).ToArray();
            return result;
        }

        /// <summary>Upgrade any file and get the documents of each collection. The errors are in _rebuild_errors.</summary>
        public static Dictionary<string, List<BsonDocument>> UpgradeAny(byte[] bytes, string password = null)
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "litedb-2826-" + Guid.NewGuid().ToString("n")));
            try
            {
                var path = Path.Combine(directory.FullName, "old.db");
                File.WriteAllBytes(path, bytes);
                using (var db = new LiteDatabase(new ConnectionString { Filename = path, Password = password, Upgrade = true }))
                {
                    var result = db.GetCollectionNames().ToDictionary(x => x, x => db.GetCollection(x).FindAll().ToList());
                    if (result.ContainsKey(Errors) == false) result[Errors] = new List<BsonDocument>();
                    return result;
                }
            }
            finally
            {
                directory.Delete(true);
            }
        }

        /// <summary>What a changed bit in an encrypted file leaves of a block of 16 bytes</summary>
        public static void Garble(byte[] page, int block)
        {
            var bytes = new byte[16];
            new Random(block).NextBytes(bytes);
            bytes.CopyTo(page, block * bytes.Length);
        }

        public const string Errors = "_rebuild_errors";

        public static List<string> Messages(this Dictionary<string, List<BsonDocument>> result) =>
            result[Errors].Select(x => x["message"].AsString).ToList();

        public static IEnumerable<int> Ids(this Dictionary<string, List<BsonDocument>> result, string collection) =>
            result[collection].Select(x => x["_id"].AsInt32);
    }
}
