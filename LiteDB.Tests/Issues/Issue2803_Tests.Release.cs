using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>The end of a failed query, export, open or handle fails as well.</summary>
    public partial class Issue2803_Tests
    {
        private const string ReleaseKey = "LiteDB.SharedRelease";

        /// <summary>The export writes its buffered rows when it closes the file, which fails again on a full disk.</summary>
        [Theory]
        [InlineData("json")]
        [InlineData("csv")]
        public void Failed_export_to_a_full_disk_reports_why_the_query_failed(string format)
        {
            if (!File.Exists("/dev/full")) return;
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var first = new FormatException("the source failed");
            IEnumerable<BsonDocument> Source()
            {
                yield return Row(1);
                throw first;
            }
            engine.RegisterSystemCollection("$failing", () => Source());

            var failure = Record.Exception(() => db.Execute("SELECT $ INTO $file({ format: '" + format + "', filename: '/dev/full', overwritten: true }) FROM $failing"));

            failure.Should().BeSameAs(first);
            failure.Data["LiteDB.OutputFile"].Should().BeAssignableTo<IOException>();

            Record.Exception(() => db.Execute("SELECT $ INTO $file({ format: '" + format + "', filename: '/dev/full', overwritten: true }) FROM $cols"))
                .Should().BeAssignableTo<IOException>("a failure of the file alone is still thrown");
        }

        /// <summary>A failure of the release of the query's own transaction.</summary>
        [Theory]
        [InlineData("plan")]
        [InlineData("first")]
        [InlineData("second")]
        [InlineData("transform-first")]
        [InlineData("transform-second")]
        public void Failed_release_of_a_query_is_attached(string failing)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new FormatException("the query failed");
            var release = new InvalidOperationException("injected release failure");
            var reads = 0;
            var armed = false;
            var settings = file.Settings();
            settings.ReadTransform = (_, value) => armed && failing == (++reads == 1 ? "transform-first" : "transform-second") && (reads == 1 || failing == "transform-second") ? throw first : value;
            using (var engine = new LiteEngine(settings))
            {
                IEnumerable<BsonDocument> Source()
                {
                    if (failing == "first") throw first;
                    yield return Row(1);
                    if (failing == "second") throw first;
                    yield return Row(2);
                }
                engine.RegisterSystemCollection("$failing", () => failing == "plan" ? throw first : Source());
                var thrown = false;
                armed = true;
                engine.GetMonitor().AfterTransactionExit = () =>
                {
                    if (thrown) return;
                    thrown = true;
                    throw release;
                };
                Exception failure;
                try
                {
                    failure = Record.Exception(() =>
                    {
                        using var reader = engine.Query("$failing", new Query());
                        while (reader.Read()) { }
                    });
                }
                finally { engine.GetMonitor().AfterTransactionExit = null; armed = false; }

                thrown.Should().BeTrue();
                failure.Should().BeSameAs(first);
                Attached(failure, release, "LiteDB.QueryRelease");
                engine.GetMonitor().Transactions.Should().BeEmpty();
            }
            file.Verify();
        }

        /// <summary>A Shared read ends in several ways; each keeps the error of the query.</summary>
        [Theory]
        [InlineData("snapshot", true)]
        [InlineData("snapshot", false)]
        [InlineData("nested", false)]
        public void Failed_release_after_a_failed_shared_read_is_attached(string path, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new FormatException("the transform failed");
            var release = new IOException("injected release failure");
            var armed = false;
            var settings = Sharing(file, oneFile);
            settings.ReadTransform = (collection, value) => armed && collection == "rows" ? throw first : value;
            using (var engine = new SharedEngine(settings))
            {
                var releases = 0;
                engine.OwnershipStage = stage => { if (armed && stage == "ended-transaction-thread" && releases++ == 0) throw release; };
                void Read()
                {
                    using var reader = engine.Query("rows", new Query());
                    while (reader.Read()) { }
                }
                IEnumerable<BsonDocument> Input()
                {
                    armed = true;
                    Read();
                    yield break;
                }
                Exception failure;
                if (path == "nested") failure = Record.Exception(() => engine.Insert("other", Input(), BsonAutoId.Int32));
                else
                {
                    armed = true;
                    failure = Record.Exception(Read);
                }
                armed = false;

                releases.Should().BeGreaterThan(0);
                failure.Should().BeSameAs(first);
                Attached(failure, release, ReleaseKey);
                engine.Insert("rows", new[] { Row(21) }, BsonAutoId.Int32);
            }
            file.Verify(21);
        }

        /// <summary>A result that fails while it is read is disposed by the using block or foreach around it.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Dispose_of_a_result_that_failed_does_not_replace_its_error(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var first = new IOException("injected read failure");
            var release = new IOException("injected close failure");
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var closes = 0;
                db.BeginTrans().Should().BeTrue();
                db.GetCollection("rows").Insert(Row(10));
                var failure = Record.Exception(() =>
                {
                    using var reader = engine.Query("large", new Query());
                    reader.Read().Should().BeTrue();
                    Core(engine).SimulateDiskReadFail = _ => throw first;
                    engine.OwnershipStage = stage => { if (stage == "core-closed" && closes++ == 0) throw release; };
                    while (reader.Read()) { }
                });

                failure.ToString().Should().Contain(first.Message);
                Attached(failure, release, ReleaseKey);
                Record.Exception(() => db.Commit()).ToString().Should().Contain(first.Message, "the transaction is lost");
                closes.Should().BeGreaterThan(0);
                db.GetCollection("rows").Insert(Row(21));
                db.DropCollection("large");
            }
            file.Verify(21);
        }

        /// <summary>The commit of a transaction that a failed read ended says why, also when the release fails.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Commit_of_a_lost_transaction_reports_why_it_was_lost(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new IOException("injected read failure");
            var release = new IOException("injected close failure");
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var closes = 0;
                db.BeginTrans().Should().BeTrue();
                db.GetCollection("rows").Insert(Row(10));
                ((EngineState)Field(Core(engine), "_state")).Stop(first);
                engine.OwnershipStage = stage => { if (stage == "core-closed" && closes++ == 0) throw release; };

                var failure = Record.Exception(() => db.Commit());

                closes.Should().BeGreaterThan(0);
                failure.ToString().Should().Contain(first.Message);
                Attached(failure, release, ReleaseKey);
                db.Commit().Should().BeFalse("the loss was reported");
                db.GetCollection("rows").Insert(Row(21));
            }
            file.Verify(21);
        }

#if NET8_0_OR_GREATER
        /// <summary>The database cannot be opened, and giving back the ownership fails too.</summary>
        [Theory]
        [InlineData("insert", true)]
        [InlineData("begin", true)]
        [InlineData("handle", true)]
        public void Failed_open_is_reported_when_the_release_fails(string call, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new IOException("injected open failure");
            var release = new IOException("injected release failure");
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var releases = 0;
                engine.SimulateOpenEngine = () => throw first;
                SharedMutexPin.TenureReleaseStage = () => { if (releases++ == 0) throw release; };
                Exception failure;
                try
                {
                    failure = Record.Exception(() =>
                    {
                        if (call == "insert") db.GetCollection("rows").Insert(Row(20));
                        else if (call == "begin") db.BeginTrans();
                        else db.BeginTransaction();
                    });
                }
                finally
                {
                    engine.SimulateOpenEngine = null;
                    SharedMutexPin.TenureReleaseStage = null;
                }

                releases.Should().BeGreaterThan(0);
                failure.Should().BeSameAs(first);
                Attached(failure, release, ReleaseKey);
                db.GetCollection("rows").Insert(Row(21));
            }
            file.Verify(21);
        }
#endif

        /// <summary>The end of a Shared handle: its own failure, then the release.</summary>
        [Theory]
        [InlineData("commit", true)]
        [InlineData("rollback", true)]
        [InlineData("dispose", true)]
        [InlineData("commit", false)]
        [InlineData("rollback", false)]
        [InlineData("dispose", false)]
        public void Failed_release_after_the_failed_end_of_a_handle_is_attached(string call, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected failure of the call"));
            var release = new IOException("injected close failure");
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var closes = 0;
                var transaction = db.BeginTransaction();
                transaction.GetCollection("rows").Insert(Row(10, 20000));
                ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                engine.OwnershipStage = stage => { if (stage == "core-closed" && closes++ == 0) throw release; };

                var failure = Record.Exception(() =>
                {
                    if (call == "commit") transaction.Commit();
                    else if (call == "rollback") transaction.Rollback();
                    else transaction.Dispose();
                });

                fault.Hits.Should().Be(1);
                closes.Should().BeGreaterThan(0);
                failure.Should().BeSameAs(fault.Error);
                Attached(failure, release, ReleaseKey);
                transaction.Dispose();
                db.GetCollection("rows").Insert(Row(21));
            }
            file.Verify(21);
        }

        [Fact]
        public void File_stream_that_was_saved_says_it_is_closed()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var stream = db.FileStorage.OpenWrite("a", "a.bin");
            stream.Write(Content, 0, 10);
            stream.Dispose();
            for (var i = 0; i < 2; i++)
            {
                Record.Exception(() => stream.Flush()).Should().BeOfType<ObjectDisposedException>();
                Record.Exception(() => stream.Write(Content, 0, 1)).Should().BeOfType<ObjectDisposedException>();
            }
            using var reader = db.FileStorage.OpenRead("a");
            reader.Flush();
            Record.Exception(() => reader.Write(Content, 0, 1)).Should().BeOfType<NotSupportedException>();
            reader.Length.Should().Be(10);
        }

        private static void Fill(Database file)
        {
            using var db = new LiteDatabase(new LiteEngine(file.Settings()));
            db.GetCollection("large").Insert(Enumerable.Range(1, 400).Select(id => Row(id, 5000)));
        }
    }
}
