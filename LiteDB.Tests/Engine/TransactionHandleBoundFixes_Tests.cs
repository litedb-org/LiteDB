using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Database;
using LiteDB.Tests.Mapper;
using LiteDB.Tests.Regressions;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Engine
{
    // Fixes made for ordinary collections and queries (#3136 mapper clones, #3139 LINQ lifted
    // comparisons, #3140 damaged vector metadata, #3137 legacy-format validation) on the paths a
    // transaction handle runs them on: its bound collections use the database's mapper and LINQ
    // translator, and its statements run on the handle's own engine transaction.
    [Collection(GlobalMapperCollection.Name)]
    public class TransactionHandleBoundFixes_Tests
    {
        private const string Direct = "direct", LeaseFile = "lease-file", OneFile = "one-file";

#if NET8_0_OR_GREATER
        [OneFileFact]
        public void Mapped_Bound_collections_use_the_registered_attributes_and_lifted_comparisons_of_the_database_mapper() =>
            Bound_collections_use_the_registered_attributes_and_lifted_comparisons_of_the_database_mapper(OneFile);
#endif

        [Theory]
        [InlineData(Direct)]
        [InlineData(LeaseFile)]
        public void Bound_collections_use_the_registered_attributes_and_lifted_comparisons_of_the_database_mapper(string mode)
        {
            using var file = new TempFile();
            var original = BsonMapper.Global;
            var global = new BsonMapper();
            global.RegisterIdAttribute(typeof(AttributeMappingClone_Tests.CustomIdAttribute));
            global.RegisterIgnoreAttribute(typeof(AttributeMappingClone_Tests.CustomIgnoreAttribute));
            BsonMapper.Global = global;
            try
            {
                var values = new int?[] { null, -1, 0, 5, 6 };
                var id = 0;
                var source = (from left in values from right in values
                    select new LinqLiftedComparison_Tests.Row { Id = ++id, N = left, Other = right }).ToArray();
                var predicates = LinqLiftedComparison_Tests.Predicates()
                    .Select(x => (Expression<Func<LinqLiftedComparison_Tests.Row, bool>>)x[0]).ToArray();
                predicates.Should().NotBeEmpty();

                // The database uses the global mapper itself; a handle binds that same mapper.
                using (var db = Open(file, mode))
                {
                    using var tx = db.BeginTransaction();
                    var registered = tx.GetCollection<AttributeMappingClone_Tests.RegisteredRow>("registered");
                    registered.Insert(new AttributeMappingClone_Tests.RegisteredRow { Id = 7, Key = 42, Secret = "private", Name = "keep" });
                    var raw = tx.GetCollection("registered").FindAll().Should().ContainSingle().Which;
                    raw["_id"].AsInt32.Should().Be(42, "the registered ID attribute selects the key inside a handle too");
                    raw.ContainsKey("Secret").Should().BeFalse("the registered ignore attribute applies inside a handle too");
                    registered.FindById(42).Name.Should().Be("keep");
                    registered.Query().Where(x => x.Key == 42).Count().Should().Be(1);

                    var rows = tx.GetCollection<LinqLiftedComparison_Tests.Row>("rows");
                    rows.Insert(source).Should().Be(source.Length);
                    for (var indexed = 0; indexed < 2; indexed++)
                    {
                        foreach (var predicate in predicates)
                        {
                            var expected = source.Where(predicate.Compile()).Select(x => x.Id).ToArray();
                            rows.Find(predicate).Select(x => x.Id).Should().BeEquivalentTo(expected, predicate.ToString());
                            rows.Query().Where(predicate).ToEnumerable().Select(x => x.Id).ToArray()
                                .Should().BeEquivalentTo(expected, predicate.ToString());
                        }
                        rows.EnsureIndex(x => x.N);
                        rows.EnsureIndex(x => x.Other);
                    }
                    tx.Commit();

                    // The same predicates through the ordinary collection of the same database.
                    var ordinary = db.GetCollection<LinqLiftedComparison_Tests.Row>("rows");
                    foreach (var predicate in predicates)
                        ordinary.Find(predicate).Select(x => x.Id).Should()
                            .BeEquivalentTo(source.Where(predicate.Compile()).Select(x => x.Id), predicate.ToString());
                }

                // A fresh explicit mapper reads the raw persisted BSON.
                using var reopened = new LiteDatabase(file.Filename, new BsonMapper());
                var stored = reopened.GetCollection("registered").FindAll().Should().ContainSingle().Which;
                stored["_id"].AsInt32.Should().Be(42);
                stored["Id"].AsInt32.Should().Be(7);
                stored.ContainsKey("Secret").Should().BeFalse();
                reopened.GetCollection("rows").Count().Should().Be(source.Length);
            }
            finally { BsonMapper.Global = original; }
        }

#if NET8_0_OR_GREATER
        [OneFileTheory]
        [InlineData("write")]
        [InlineData("query")]
        public void Mapped_Refused_vector_operation_fails_the_handle_and_rolls_back_all_of_its_writes(string operation) =>
            Refused_vector_operation_fails_the_handle_and_rolls_back_all_of_its_writes(OneFile, operation);
#endif

        // A handle has no statement savepoint: a refused statement ends it as Failed and
        // nothing it wrote remains, in the damaged collection or in any other.
        [Theory]
        [InlineData(Direct, "write")]
        [InlineData(Direct, "query")]
        [InlineData(LeaseFile, "write")]
        [InlineData(LeaseFile, "query")]
        public void Refused_vector_operation_fails_the_handle_and_rolls_back_all_of_its_writes(string mode, string operation)
        {
            using var file = new TempFile();
            VectorMetadataDamageFiles.Create(file.Filename, null, "current", VectorDistanceMetric.Euclidean);
            VectorMetadataDamageFiles.Damage(file.Filename, null, "metric");

            using (var db = Open(file, mode))
            {
                var tx = db.BeginTransaction();
                tx.GetCollection("unrelated").Insert(new BsonDocument { ["_id"] = 8, ["value"] = "handle" });
                Action refused = operation == "write"
                    ? () => tx.GetCollection("docs").Insert(VectorMetadataDamageFiles.VectorDocument(3, 1f, 2f))
                    : (Action)(() => tx.GetCollection("docs").Query().TopKNear("Embedding", new[] { 1f, 0f }, 1).ToArray());
                var error = refused.Should().Throw<LiteException>().Which;
                error.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE);
                error.Message.Should().Contain("Rebuild").And.Contain("docs").And.Contain("embedding");

                tx.State.Should().Be(LiteTransactionState.Failed);
                db.TransactionHandles.ActiveCount.Should().Be(0);
                Action reuse = () => tx.GetCollection("unrelated").Count();
                reuse.Should().Throw<InvalidOperationException>("a failed handle cannot run further statements");
                Action commit = tx.Commit;
                commit.Should().Throw<InvalidOperationException>();
                tx.Dispose();
                tx.State.Should().Be(LiteTransactionState.Failed);

                // The refusal did not stop the engine: the connection, ordinary calls and a new
                // handle keep working on healthy collections, and the earlier write is gone.
                (db.GetCollection("unrelated").FindById(8) == null).Should().BeTrue("the failed handle rolled its earlier write back");
                db.GetCollection("unrelated").FindById(7)["value"].AsString.Should().Be("preserve me");
                using (var next = db.BeginTransaction())
                {
                    (next.GetCollection("unrelated").FindById(8) == null).Should().BeTrue();
                    next.GetCollection("unrelated").Insert(new BsonDocument { ["_id"] = 9, ["value"] = "next" });
                    next.Commit();
                }
                db.Checkpoint();
            }

            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("unrelated").FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x).Should().Equal(7, 9);
            // The damaged collection page is still as it was: nothing replaced its metadata.
            Action query = () => reopened.GetCollection("docs").Query().TopKNear("Embedding", new[] { 1f, 0f }, 1).ToArray();
            query.Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INVALID_DATAFILE_STATE);
        }

        // The lease-file Shared path opens its engine with the first operation. When that
        // operation is a handle begin, the legacy-format rules refuse it the same way.
        [Theory]
        [InlineData(null)]
        [InlineData("migration-power-loss")]
        public void Handle_begin_as_the_first_Shared_operation_meets_the_legacy_format_refusal_unchanged(string password)
        {
            using var source = new ConvertedWalFiles(password);
            var directory = Path.Combine(Path.GetTempPath(), "litedb-handle-3137-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var filename = Path.Combine(directory, "test.db");
                var log = FileHelper.GetLogFile(filename);
                File.WriteAllBytes(filename, source.Legacy);
                File.WriteAllBytes(log, source.Wal);
                var settings = new EngineSettings { Filename = filename, Password = password, SharedOneFile = false };

                using (var engine = new SharedEngine(settings))
                using (var db = new LiteDatabase(engine))
                {
                    for (var attempt = 0; attempt < 2; attempt++)
                    {
                        Action begin = () => db.BeginTransaction();
                        begin.Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INVALID_DATABASE)
                            .WithMessage("*log*data file*");
                        db.TransactionHandles.ActiveCount.Should().Be(0, "a refused begin publishes no handle");
                        File.ReadAllBytes(filename).Should().Equal(source.Legacy);
                        File.ReadAllBytes(log).Should().Equal(source.Wal, "recovery evidence must survive the refused begin");
                    }
                }
                File.ReadAllBytes(filename).Should().Equal(source.Legacy, "closing the refused connection changes nothing");
                File.ReadAllBytes(log).Should().Equal(source.Wal);

                // The documented way out: the data file alone is accepted, through a handle too.
                File.Delete(log);
                using (var engine = new SharedEngine(settings))
                using (var db = new LiteDatabase(engine))
                using (var tx = db.BeginTransaction())
                {
                    tx.GetCollection("rows").Count().Should().BeGreaterThan(0);
                    tx.Commit();
                }
            }
            finally { WindowsFileRelease.DeleteDirectory(directory); }
        }

        private static LiteDatabase Open(string file, string mode)
        {
            if (mode == Direct) return new LiteDatabase(new ConnectionString { Filename = file, Connection = ConnectionType.Direct });
            return new LiteDatabase(new SharedEngine(new EngineSettings { Filename = file, SharedOneFile = mode == OneFile }));
        }
    }
}
