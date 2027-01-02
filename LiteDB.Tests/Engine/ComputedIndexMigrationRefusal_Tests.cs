using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;
using static LiteDB.Tests.Engine.OrderedIndexFixtures;

namespace LiteDB.Tests.Engine
{
    /// <summary>Contents that make the rebuild of computed indexes impossible leave the file usable (#3191).</summary>
    public class ComputedIndexMigrationRefusal_Tests
    {
        [Theory]
        [InlineData(null, ConnectionType.Direct)]
        [InlineData(null, ConnectionType.Shared)]
        [InlineData(Password, ConnectionType.Direct)]
        [InlineData(Password, ConnectionType.Shared)]
        public void Keys_that_now_collide_leave_the_file_usable_until_the_index_is_dropped(string password, ConnectionType connection)
        {
            using var file = Create(password, engine => AddStaleRows(engine, "rows", unique: true));
            var before = Bytes(file.Filename);
            var settings = new ConnectionString { Filename = file.Filename, Password = password, Connection = connection };
            for (var open = 0; open < 2; open++)
            {
                using (var db = new LiteDatabase(settings))
                {
                    Pending(db).Should().BeTrue();
                    Ids(db.GetCollection("rows"), 1).Should().Equal(1, 3);
                    Ids(db.GetCollection("rows"), 2).Should().BeEmpty();
                }
                Bytes(file.Filename).Should().Equal(before, "a rebuild that cannot succeed must not write");
            }
            using (var db = new LiteDatabase(settings))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(Row(7, new BsonArray { 1 }, new BsonArray { 2 }, new BsonArray { 3 }));
                rows.DeleteMany(Distinct + " = 3").Should().Be(1);
                rows.Update(Row(3, new BsonArray { 6 })).Should().BeTrue();
                rows.DropIndex("distinct").Should().BeTrue();
            }
            using (var db = new LiteDatabase(settings))
            {
                Pending(db).Should().BeFalse();
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("distinct", Distinct);
                Ids(rows, 1).Should().Equal(1, 3);
                rows.FindById(3)["L"][0]["T"][0].AsInt32.Should().Be(6);
            }
            Revision(file.Filename, password).Should().Be(EnginePragmas.INDEX_ORDER_VERSION);
        }

        [Fact]
        public void A_collision_is_found_before_an_earlier_collection_is_written()
        {
            using var file = Create(null, engine =>
            {
                engine.Insert("large", Enumerable.Range(1, 2000).Select(i => new BsonDocument { ["_id"] = i, ["Name"] = "n" + i }), BsonAutoId.Int32);
                engine.EnsureIndex("large", "upper", "UPPER($.Name)", false);
                AddStaleRows(engine, "rows", unique: true);
            });
            var before = Bytes(file.Filename);
            new LiteEngine(new EngineSettings { Filename = file.Filename, TransactionPageLimit = 4 }).Dispose();
            Bytes(file.Filename).SequenceEqual(before).Should().BeTrue();
        }

        [Fact]
        public void A_full_database_opens_unchanged_and_migrates_with_a_larger_limit()
        {
            const int count = 2000;
            using var file = Create(count: count);
            var stored = 4L * Constants.PAGE_SIZE;
            SetLimit(file.Filename, stored);
            var before = Bytes(file.Filename);
            foreach (var tooSmall in new long?[] { null, stored, stored * 2 })
            {
                using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, IndexMigrationLimitSize = tooSmall }))
                {
                    Verify(db, count);
                    Pending(db).Should().BeTrue();
                    db.LimitSize.Should().Be(stored);
                }
                Bytes(file.Filename).SequenceEqual(before).Should().BeTrue();
            }

            var limit = 64L * 1024 * 1024;
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, IndexMigrationLimitSize = limit }))
            {
                Verify(db, count);
                Pending(db).Should().BeFalse();
                db.LimitSize.Should().Be(limit);
            }
        }

        [Fact]
        public void A_limit_left_over_from_an_earlier_migration_does_not_matter()
        {
            using var file = Create();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, IndexMigrationLimitSize = 64L << 20 });
            Verify(db);
            Pending(db).Should().BeFalse();
            db.LimitSize.Should().Be(long.MaxValue);
        }

        [Fact]
        public void A_limit_that_leaves_room_reaches_the_pages_of_the_rebuild()
        {
            using var file = GrowingIndex();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, IndexMigrationLimitSize = 64L << 20 });
            Pending(db).Should().BeFalse();
            db.LimitSize.Should().Be(64L << 20);
        }

        [Theory]
        [InlineData("key")]
        [InlineData("vector")]
        [InlineData("growth")]
        public void What_cannot_fit_is_found_before_anything_is_written(string kind)
        {
            using var file = kind == "growth" ? GrowingIndex() : Create(null, engine =>
            {
                engine.Insert("rows", Enumerable.Range(1, 400).Select(i => new BsonDocument { ["_id"] = i, ["Name"] = "n" + i }), BsonAutoId.Int32);
                if (kind == "vector")
                    engine.EnsureVectorIndex("rows", "vector", "[$._id, 1]", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
                else
                {
                    engine.EnsureIndex("rows", "upper", "UPPER($.Name)", false);
                    ReplaceDocument(engine, "rows", new BsonDocument { ["_id"] = 400, ["Name"] = new string('a', 2000) });
                }
            });
            if (kind == "vector") SetLimit(file.Filename, new FileInfo(file.Filename).Length);
            var before = Bytes(file.Filename);
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = file.Filename, TransactionPageLimit = 4 })))
                Pending(db).Should().BeTrue();
            Bytes(file.Filename).SequenceEqual(before).Should().BeTrue();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_shared_connection_tries_once_and_then_reads_snapshots(bool readOnly)
        {
            using var file = Create(null, engine => AddStaleRows(engine, "triedonce", unique: true));
            using var warnings = new Warnings();
            using (var shared = new SharedEngine(new EngineSettings { Filename = file.Filename, ReadOnly = readOnly }))
            using (var db = new LiteDatabase(shared, disposeOnClose: false))
            {
                for (var i = 0; i < 4; i++) Ids(db.GetCollection("triedonce"), 1).Should().Equal(1, 3);
                shared.SnapshotOpens.Should().BeGreaterThan(0);
                for (var i = 0; i < 4 && !readOnly; i++) db.GetCollection("other").Insert(new BsonDocument());
            }
            warnings.CountAfterFlush(expected: !readOnly).Should().Be(readOnly ? 0 : 1);
        }

        [Fact]
        public void A_shared_connection_reads_a_file_that_it_may_not_write()
        {
            using var file = Create();
            File.SetAttributes(file.Filename, FileAttributes.ReadOnly);
            try
            {
                // A Shared connection that may write is refused for such a file, unless an administrator opens it.
                using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Connection = ConnectionType.Shared, ReadOnly = true });
                for (var i = 0; i < 3; i++) Verify(db);
            }
            finally { File.SetAttributes(file.Filename, FileAttributes.Normal); }
        }

        private static void SetLimit(string filename, long limit) => IndexMigrationFixtures.Rewrite(filename, null, header =>
            Array.Copy(BitConverter.GetBytes(limit), 0, header, EnginePragmas.P_LIMIT_SIZE, 8));

        // A full database whose index holds short keys for documents that now compute long ones.
        private static TempFile GrowingIndex()
        {
            var file = Create(null, engine =>
            {
                engine.Insert("rows", Enumerable.Range(1, 400).Select(i => new BsonDocument { ["_id"] = i, ["Name"] = "n" + i }), BsonAutoId.Int32);
                engine.EnsureIndex("rows", "upper", "UPPER($.Name)", false);
                for (var i = 1; i <= 400; i++)
                    ReplaceDocument(engine, "rows", new BsonDocument { ["_id"] = i, ["Name"] = new string('a', 300) + i });
            });
            SetLimit(file.Filename, new FileInfo(file.Filename).Length);
            return file;
        }

        private sealed class Warnings : TraceListener
        {
            private int _count;
            internal Warnings() => Trace.Listeners.Add(this);
            public override void Write(string message) { }
            public override void WriteLine(string message) { }
            public override void TraceEvent(TraceEventCache cache, string source, TraceEventType type, int id, string message)
            {
                if (message.Contains("'triedonce'")) Interlocked.Increment(ref _count);
            }

            internal int CountAfterFlush(bool expected)
            {
                // Warnings are queued to the thread pool.
                SpinWait.SpinUntil(() => Volatile.Read(ref _count) > 0, expected ? 30000 : 1000);
                Thread.Sleep(100);
                return Volatile.Read(ref _count);
            }

            protected override void Dispose(bool disposing) { Trace.Listeners.Remove(this); base.Dispose(disposing); }
        }
    }
}
