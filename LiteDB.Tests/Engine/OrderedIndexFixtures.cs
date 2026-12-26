using System;
using System.IO;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Files of index revision 1, as 6.0 prereleases write them: ordered by the current comparer,
    /// but with computed keys that the current engine no longer computes (#3191). Row 1 computed 2
    /// because FIRST gave a CLR null for the empty list, which differs from the BSON null beside it;
    /// it now computes 1. The stale state is made by replacing the stored document only.
    /// </summary>
    internal static class OrderedIndexFixtures
    {
        internal const string Password = "ordered";
        internal const string Distinct = "COUNT(DISTINCT(MAP($.L[*] => FIRST(@.T[*]))))";
        internal const string Vector = "[COUNT(DISTINCT(MAP($.L[*] => FIRST(@.T[*])))), 1]";
        private static readonly BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;

        internal static BsonDocument[] Rows(int count = 3) => Enumerable.Range(1, count)
            .Select(i => i == 1 ? Row(1, new BsonArray(), new BsonArray { BsonValue.Null })
                : i == 3 ? Row(3, new BsonArray { 5 })
                : Row(i, new BsonArray { i }, new BsonArray { -i })).ToArray();

        internal static BsonDocument Row(int id, params BsonArray[] lists) => new BsonDocument
        {
            ["_id"] = id, ["Name"] = "n" + id,
            // Repeated long names make the compact encoding beneficial in Auto mode.
            ["FirstRepeatedFieldName"] = 1, ["SecondRepeatedFieldName"] = 2, ["ThirdRepeatedFieldName"] = 3,
            ["L"] = new BsonArray(lists.Select(x => new BsonDocument { ["T"] = x }))
        };

        /// <summary>The document as the prerelease indexed it: its lists give two different values.</summary>
        internal static BsonDocument OldRow1() => Row(1, new BsonArray { 0 }, new BsonArray { BsonValue.Null });

        /// <summary>Writes a revision 1 file with the given steps.</summary>
        internal static TempFile Create(string password, Action<LiteEngine> write)
        {
            var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, Password = password }))
            {
                write(engine);
                engine.Checkpoint();
            }
            SetRevision(file.Filename, password, EnginePragmas.INDEX_ORDERED_VERSION);
            return file;
        }

        internal static void AddStaleRows(LiteEngine engine, string collection, string expression = Distinct, bool unique = false)
        {
            var rows = Rows();
            engine.Insert(collection, unique ? new[] { OldRow1(), rows[2] } : new[] { OldRow1(), rows[1], rows[2] }, BsonAutoId.Int32);
            engine.EnsureIndex(collection, "distinct", expression, unique);
            ReplaceDocument(engine, collection, rows[0]);
        }

        internal static bool Pending(ILiteDatabase db) =>
            db.GetCollection("$database").FindAll().Single()["indexRebuildPending"].AsBoolean;

        internal static TempFile Create(string password = null, CompactStorageMode storage = CompactStorageMode.Auto,
            bool wal = false, bool computed = true, bool vector = false, int count = 3, byte format = 0)
        {
            var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, Password = password, CompactStorage = storage }))
            {
                if (wal) engine.Pragma(Pragmas.CHECKPOINT, 0);
                var rows = Rows(count);
                rows[0] = OldRow1();
                engine.Insert("rows", rows, BsonAutoId.Int32);
                engine.EnsureIndex("rows", "Name", "$.Name", true);
                if (computed) engine.EnsureIndex("rows", "distinct", Distinct, false);
                if (vector) engine.EnsureVectorIndex("rows", "vector", Vector, new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
                engine.Insert("plain", new[] { new BsonDocument { ["_id"] = 1, ["v"] = "kept" } }, BsonAutoId.Int32);
                if (!wal) engine.Checkpoint();
                ReplaceDocument(engine, "rows", Rows(1)[0]);
                if (!wal) engine.Checkpoint();
                if (format != 0) Promote(engine, format);
            }
            if (password == null && storage == CompactStorageMode.Auto)
                ContainsCompactDocument(Bytes(file.Filename)).Should().BeTrue("Auto must have written compact documents");
            File.Exists(FileHelper.GetLogFile(file.Filename)).Should().Be(wal);
            SetRevision(file.Filename, password, EnginePragmas.INDEX_ORDERED_VERSION);
            return file;
        }

        internal static void SetRevision(string filename, string password, byte revision) =>
            IndexMigrationFixtures.Rewrite(filename, password, header => header[EnginePragmas.P_INDEX_ORDER_VERSION] = revision);

        internal static byte Revision(string filename, string password = null) =>
            IndexMigration_Tests.ReadHeader(filename, password)[EnginePragmas.P_INDEX_ORDER_VERSION];

        /// <summary>Data file and log together, to show that nothing was written.</summary>
        internal static byte[] Bytes(string filename)
        {
            var log = FileHelper.GetLogFile(filename);
            var data = File.ReadAllBytes(filename);
            return File.Exists(log) ? data.Concat(File.ReadAllBytes(log)).ToArray() : data;
        }

        internal static bool ContainsCompactDocument(byte[] bytes)
        {
            var magic = BitConverter.GetBytes(unchecked((int)0xC14C4442));
            return Enumerable.Range(0, bytes.Length - 3).Any(i => bytes[i] == magic[0] && bytes[i + 1] == magic[1] &&
                bytes[i + 2] == magic[2] && bytes[i + 3] == magic[3]);
        }

        /// <summary>Every document is kept and the computed index answers like the documents.</summary>
        internal static void Verify(ILiteDatabase db, int count = 3)
        {
            var rows = db.GetCollection("rows");
            rows.FindAll().OrderBy(x => x["_id"].AsInt32).Select(x => x.ToString())
                .Should().Equal(Rows(count).Select(x => x.ToString()));
            db.GetCollection("plain").FindById(1)["v"].AsString.Should().Be("kept");
            rows.FindOne("$.Name = 'n1'")["_id"].AsInt32.Should().Be(1);
            Ids(rows, 1).Should().Equal(1, 3);
            Ids(rows, 2).Should().Equal(Enumerable.Range(1, count).Where(x => x != 1 && x != 3));
        }

        internal static int[] Ids(ILiteCollection<BsonDocument> rows, int key) =>
            rows.Find(Distinct + " = " + key).Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();

        internal static void ReplaceDocument(LiteEngine engine, string collection, BsonDocument document)
        {
            Func<TransactionService, bool> replace = transaction =>
            {
                var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, false);
                var indexer = new IndexService(snapshot, Collation.Binary, uint.MaxValue);
                var node = indexer.Find(snapshot.CollectionPage.PK, document["_id"], false, Query.Ascending);
                new DataService(snapshot, uint.MaxValue).Update(snapshot.CollectionPage, node.DataBlock, document);
                return true;
            };
            typeof(LiteEngine).GetMethod("AutoTransaction", Hidden).MakeGenericMethod(typeof(bool))
                .Invoke(engine, new object[] { replace });
        }

        private static void Promote(LiteEngine engine, byte version)
        {
            var disk = (DiskService)typeof(LiteEngine).GetField("_disk", Hidden).GetValue(engine);
            disk.PromoteFileFormat(version);
            ((HeaderPage)typeof(LiteEngine).GetField("_header", Hidden).GetValue(engine)).EnsureVersion(version);
        }
    }
}
