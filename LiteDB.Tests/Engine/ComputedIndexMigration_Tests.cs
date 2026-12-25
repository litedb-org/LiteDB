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
                db.GetCollection("rows").Query().Where(Distinct + " = 1").GetPlan()["index"]["name"].AsString
                    .Should().Be("distinct", "the index itself must answer");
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
            // A bounded search answers from the vectors in the index; row 1 is stored as [2, 1].
            using var file = Create(vector: true);
            var target = new[] { 1f, 1f };
            using (var db = new LiteDatabase(file.Filename)) Nearest(db).Should().Equal(1, 3);
            using (var db = new LiteDatabase(file.Filename)) Nearest(db).Should().Equal(1, 3);

            int[] Nearest(ILiteDatabase db) => db.GetCollection("rows").Query()
                .WhereNear(BsonExpression.Create(OrderedIndexFixtures.Vector), target, 0.5)
                .TopKNear(BsonExpression.Create(OrderedIndexFixtures.Vector), target, 2).ToArray().Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();
        }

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
        [InlineData(false)]
        [InlineData(true)]
        public void Read_only_open_of_a_file_without_computed_indexes_needs_no_writable_open(bool wal)
        {
            using var file = Create(computed: false, wal: wal);
            var before = Bytes(file.Filename);
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = true }))
            {
                Verify(db);
                db.GetCollection("rows").Query().Where("$.Name = 'n1'").GetPlan()["index"]["name"].AsString.Should().Be("Name");
            }
            Bytes(file.Filename).Should().Equal(before);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(Password)]
        public void Read_only_open_with_computed_indexes_asks_for_a_writable_open_or_scans(string password)
        {
            using var file = Create(password);
            var before = Bytes(file.Filename);
            var settings = new ConnectionString { Filename = file.Filename, Password = password, ReadOnly = true };
            Action open = () => new LiteDatabase(settings).Dispose();
            open.Should().Throw<LiteException>().WithMessage("*requires migration*legacy index scan=true*");

            settings.LegacyIndexScan = true;
            using (var db = new LiteDatabase(settings)) Verify(db);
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
