using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;
using static LiteDB.Tests.Engine.OrderedIndexFixtures;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The first writable open of an index revision 1 file regenerates its computed indexes (#3191),
    /// and leaves everything else as it is.
    /// </summary>
    public class ComputedIndexMigration_Tests
    {
        [Theory]
        [InlineData(null, "Legacy", false, 11, ConnectionType.Direct)]
        [InlineData(null, "Legacy", true, 11, ConnectionType.Direct)]
        [InlineData(null, "Auto", false, 12, ConnectionType.Direct)]
        [InlineData(null, "Auto", true, 12, ConnectionType.Direct)]
        [InlineData(null, "Auto", false, 13, ConnectionType.Direct)]
        [InlineData(null, "Auto", true, 12, ConnectionType.Shared)]
        [InlineData(Password, "Legacy", true, 11, ConnectionType.Direct)]
        [InlineData(Password, "Auto", false, 12, ConnectionType.Direct)]
        [InlineData(Password, "Auto", true, 12, ConnectionType.Shared)]
        [InlineData(Password, "Auto", false, 13, ConnectionType.Shared)]
        public void Stale_keys_are_regenerated_once(string password, string storage, bool wal, byte format, ConnectionType connection)
        {
            using var file = Create(password, (CompactStorageMode)Enum.Parse(typeof(CompactStorageMode), storage),
                wal, format: format == HeaderPage.MVCC_FILE_VERSION ? format : (byte)0);
            var settings = Connection(file, password, connection);
            using (var db = new LiteDatabase(settings))
            {
                Verify(db);
                IndexName(db.GetCollection("rows"), Distinct + " = 1").Should().Be("distinct", "the index itself must answer");
                db.Checkpoint();
            }
            Revision(file.Filename, password).Should().Be(EnginePragmas.INDEX_ORDER_VERSION);
            IndexMigration_Tests.ReadHeader(file.Filename, password)[HeaderPage.P_FILE_VERSION].Should().Be(format);

            var migrated = Bytes(file.Filename);
            using (var db = new LiteDatabase(settings)) Verify(db);
            Bytes(file.Filename).Should().Equal(migrated, "the second open must not rebuild again");
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void DeleteMany_no_longer_reaches_a_document_through_its_stale_key(ConnectionType connection)
        {
            using var file = Create();
            using (var db = new LiteDatabase(Connection(file, null, connection)))
                db.GetCollection("rows").DeleteMany(Distinct + " = 2").Should().Be(1);
            using (var db = new LiteDatabase(Connection(file, null, connection)))
            {
                var rows = db.GetCollection("rows");
                rows.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 3);
                rows.DeleteMany(Distinct + " = 1").Should().Be(2);
                rows.Count().Should().Be(0);
            }
        }

        [Fact]
        public void The_fixture_shows_the_fault_when_the_file_claims_the_current_revision()
        {
            using var file = Create();
            SetRevision(file.Filename, null, EnginePragmas.INDEX_ORDER_VERSION);
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("rows").DeleteMany(Distinct + " = 2").Should().Be(2, "row 1 computes 1 but is stored under 2");
        }

        [Fact]
        public void Computed_vector_indexes_are_regenerated()
        {
            using var file = Create(vector: true);
            for (var open = 0; open < 2; open++)
                using (var db = new LiteDatabase(file.Filename)) Nearest(db).Should().Equal(1, 3);
        }

        // A bounded search answers from the vectors in the index; row 1 is stored as [2, 1].
        private static int[] Nearest(ILiteDatabase db) =>
            NearestQuery(db).ToArray().Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();

        private static ILiteQueryableResult<BsonDocument> NearestQuery(ILiteDatabase db)
        {
            var vector = BsonExpression.Create(OrderedIndexFixtures.Vector);
            var target = new[] { 1f, 1f };
            return db.GetCollection("rows").Query().WhereNear(vector, target, 0.5).TopKNear(vector, target, 2);
        }

        private static string IndexName(ILiteCollection<BsonDocument> rows, string predicate) =>
            rows.Query().Where(predicate).GetPlan()["index"]["name"].AsString;

        [Theory]
        [InlineData(null)]
        [InlineData(Password)]
        public void A_file_without_computed_indexes_only_gets_the_new_revision(string password)
        {
            using var file = Create(password, computed: false);
            var before = BodyPages(file.Filename, password);
            using (var db = new LiteDatabase(new ConnectionString
                { Filename = file.Filename, Password = password, IndexMigrationLimitSize = 8 * Constants.PAGE_SIZE }))
            {
                Verify(db);
                db.LimitSize.Should().Be(long.MaxValue, "a limit left over from an earlier migration has nothing to do");
                db.Checkpoint();
            }
            Revision(file.Filename, password).Should().Be(EnginePragmas.INDEX_ORDER_VERSION);
            BodyPages(file.Filename, password).Should().Equal(before, "no page but the header may change");
        }

        [Theory]
        [InlineData(null, false, false)]
        [InlineData(null, true, false)]
        [InlineData(null, false, true)]
        [InlineData(Password, true, false)]
        public void Read_only_open_answers_from_documents_without_changing_the_file(string password, bool wal, bool legacyScan)
        {
            using var file = Create(password, wal: wal, vector: true);
            var before = Bytes(file.Filename);
            using (var db = new LiteDatabase(new ConnectionString
                { Filename = file.Filename, Password = password, ReadOnly = true, LegacyIndexScan = legacyScan }))
            {
                Verify(db);
                Nearest(db).Should().Equal(1, 3);
                NearestQuery(db).GetPlan()["index"]["mode"].AsString.Should().Contain("REBUILD PENDING");
                Pending(db).Should().BeTrue();
                var rows = db.GetCollection("rows");
                IndexName(rows, Distinct + " = 1").Should().NotBe("distinct");
                IndexName(rows, "$.Name = 'n1'").Should().Be("Name", "a plain field has no outdated keys");
                rows.Query().OrderBy(Distinct).ToArray().First()["_id"].AsInt32.Should().BeOneOf(1, 3);
                rows.Query().GroupBy(Distinct).Select("{ n: COUNT(*) }").ToArray().Select(x => x["n"].AsInt32).Should().Equal(2, 1);
            }
            Bytes(file.Filename).Should().Equal(before);
        }

        [Theory]
        [InlineData("aaa", "zzz")]
        [InlineData("zzz", "aaa")]
        public void Every_collection_is_covered(string plain, string stale)
        {
            using var file = Create(null, engine =>
            {
                engine.Insert(plain, Rows(), BsonAutoId.Int32);
                AddStaleRows(engine, stale);
                AddStaleRows(engine, "mmm");
            });
            using var db = new LiteDatabase(file.Filename);
            Pending(db).Should().BeFalse();
            foreach (var name in new[] { stale, "mmm" })
            {
                IndexName(db.GetCollection(name), Distinct + " = 1").Should().Be("distinct");
                Ids(db.GetCollection(name), 1).Should().Equal(1, 3);
            }
        }

        [Fact]
        public void Multikey_indexes_are_regenerated()
        {
            const string expression = "MAP($.L[*] => COUNT(DISTINCT(MAP($.L[*] => FIRST(@.T[*])))))";
            using var file = Create(null, engine => AddStaleRows(engine, "rows", expression));
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            IndexName(rows, expression + " ANY = 1").Should().Be("distinct");
            rows.Find(expression + " ANY = 1").Select(x => x["_id"].AsInt32).OrderBy(x => x).Should().Equal(1, 3);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_index_order_that_contradicts_the_collation_is_still_refused(bool readOnly)
        {
            using var file = Create(null, engine =>
            {
                engine.Insert("rows", new[] { "B", "a", "C" }.Select((x, i) => new BsonDocument { ["_id"] = i, ["Name"] = x }), BsonAutoId.Int32);
                engine.EnsureIndex("rows", "Name", "$.Name", false);
                engine.EnsureIndex("rows", "upper", "UPPER($.Name)", false);
            });
            // Stored as a, B, C; claim an ordinal order without a comparer stamp.
            IndexMigrationFixtures.Rewrite(file.Filename, null, header =>
            {
                Array.Clear(header, EnginePragmas.P_COLLATION_STAMP, 4);
                Array.Copy(BitConverter.GetBytes((int)System.Globalization.CompareOptions.Ordinal), 0, header, EnginePragmas.P_COLLATION_SORT, 4);
            });
            var before = Bytes(file.Filename);
            Action open = () => new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = readOnly }).Dispose();
            open.Should().Throw<LiteException>().WithMessage("*differs from this comparer*");
            Bytes(file.Filename).Should().Equal(before);
        }

        [Fact]
        public void A_newer_revision_is_refused_unchanged()
        {
            using var file = Create();
            SetRevision(file.Filename, null, EnginePragmas.INDEX_ORDER_VERSION + 1);
            var before = Bytes(file.Filename);
            Action open = () => new LiteDatabase(file.Filename).Dispose();
            open.Should().Throw<LiteException>().WithMessage("*differs from this comparer or runtime*");
            Bytes(file.Filename).Should().Equal(before);
        }

        [Fact]
        public void New_files_carry_the_current_revision()
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename)) db.GetCollection("rows").Insert(Rows());
            Revision(file.Filename).Should().Be(EnginePragmas.INDEX_ORDER_VERSION);
        }

        private static ConnectionString Connection(TempFile file, string password, ConnectionType connection) =>
            new ConnectionString { Filename = file.Filename, Password = password, Connection = connection };

        // All pages except the header, decrypted.
        private static byte[] BodyPages(string filename, string password)
        {
            using var factory = new FileStreamFactory(filename, password, true, false);
            using var stream = factory.GetStream(false, true);
            var bytes = new byte[stream.Length];
            stream.ReadRequired(bytes, 0, bytes.Length);
            return bytes.Skip(Constants.PAGE_SIZE).ToArray();
        }
    }
}
