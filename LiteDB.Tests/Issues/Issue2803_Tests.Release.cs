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
        [SharedLayouts("snapshot")]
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
        [SharedLayouts(false)]
        [SharedLayouts(true)]
        public void Dispose_of_a_result_that_failed_does_not_replace_its_error(bool holderFirst, bool oneFile)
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
                    try { while (reader.Read()) { } }
                    catch (IOException) when (holderFirst && oneFile)
                    {
                        // The thread that holds the mutex closes the stopped core by itself: before the Dispose, here.
                        SpinWait.SpinUntil(() => Volatile.Read(ref closes) > 0 && Field(engine, "_engine") == null, Bound).Should().BeTrue();
                        throw;
                    }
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

        /// <summary>The caller handled the error of one row and read on: a failed release is news then.</summary>
        [Theory]
        [SharedLayouts]
        public void Dispose_of_a_result_that_was_read_on_reports_its_own_failure(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var first = new FormatException("the transform failed");
            var release = new IOException("injected release failure");
            var settings = Sharing(file, oneFile);
            settings.ReadTransform = (collection, value) => collection == "large" && value["_id"] == 200 ? throw first : value;
            using (var engine = new SharedEngine(settings))
            {
                var failures = 0;
                var failure = Record.Exception(() =>
                {
                    using var reader = engine.Query("large", new Query { ForUpdate = true });
                    while (true)
                    {
                        try { if (!reader.Read()) break; }
                        catch (FormatException) { failures++; }
                    }
                    engine.OwnershipStage = stage => { if (stage == "result-reconciled") throw release; };
                });
                engine.OwnershipStage = null;

                failures.Should().Be(1);
                failure.Should().BeSameAs(release);
                first.Data.Count.Should().Be(0);
            }
        }

        /// <summary>The source of the query fails while the ended query releases it.</summary>
        [Fact]
        public void Failed_end_of_a_query_source_is_attached()
        {
            using var file = new Database(null);
            file.Seed();
            var release = new InvalidOperationException("injected failure of the source");
            using (var engine = new LiteEngine(file.Settings()))
            {
                IEnumerable<BsonDocument> Source()
                {
                    try { for (var id = 1; ; id++) yield return Row(id); }
                    finally { throw release; }
                }
                engine.RegisterSystemCollection("$endless", () => Source());
                engine.BeginTrans();
                engine.Insert("rows", new[] { Row(9) }, BsonAutoId.Int32);
                var failure = Record.Exception(() =>
                {
                    using var reader = engine.Query("$endless", new Query());
                    reader.Read().Should().BeTrue();
                    engine.Rollback();
                    while (reader.Read()) { }
                });

                failure.Should().BeOfType<LiteException>().Which.Message.Should().Contain("no more active transaction");
                Attached(failure, release, "LiteDB.QueryRelease");
            }
            file.Verify();
        }

        /// <summary>A rebuild that is refused or fails, and then cannot end its maintenance.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Failed_end_of_the_maintenance_does_not_hide_why_a_rebuild_failed(bool shared)
        {
            using var file = new Database(null);
            file.Seed();
            var release = new IOException("injected maintenance failure");
            var settings = shared ? Sharing(file, false) : file.Settings();
            settings.SharedMaintenance = () => new FailingReader(release);
            using (var engine = shared ? new SharedEngine(settings) : (ILiteEngine)new LiteEngine(settings))
            {
                Exception failure;
                if (shared)
                {
                    engine.BeginTrans();
                    engine.Insert("rows", new[] { Row(9) }, BsonAutoId.Int32);
                    failure = Record.Exception(() => engine.Rebuild(new RebuildOptions()));
                    engine.Rollback();
                }
                else
                {
                    var blocked = FileHelper.GetSuffixFile(file.Filename, "-temp", true);
                    Directory.CreateDirectory(blocked);
                    try { failure = Record.Exception(() => engine.Rebuild(new RebuildOptions())); }
                    finally { Directory.Delete(blocked); }
                }

                failure.Should().NotBeNull().And.NotBeSameAs(release);
                Attached(failure, release, ReleaseKey);
            }
            file.Verify();
        }

        /// <summary>A failed checkpoint is thrown as it is, in every mode.</summary>
        [Theory]
        [SharedLayouts]
        public void Failed_checkpoint_of_a_shared_connection_throws_the_failure(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new Fault(new IOException("injected data write failure"));
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            {
                engine.BeginTrans();
                engine.Insert("rows", new[] { Row(20) }, BsonAutoId.Int32);
                engine.Commit();
                SharedOwnershipEvents.CoreStage = (connection, core, stage) =>
                {
                    if (ReferenceEquals(connection, engine) && stage == SharedOwnershipEvents.Opened) core.SimulateDataWriteFail = first.Hit;
                };
                if (Core(engine) != null) Core(engine).SimulateDataWriteFail = first.Hit;
                Exception failure;
                try { failure = Record.Exception(() => engine.Checkpoint()); }
                finally { SharedOwnershipEvents.CoreStage = null; }

                first.Hits.Should().Be(1);
                failure.Should().BeSameAs(first.Error);
            }
            file.Verify(20);
        }

        /// <summary>The connection is disposed by the callback of a call that then fails; the close waits for its end.</summary>
        [Fact]
        public void Failed_deferred_dispose_does_not_hide_why_the_call_failed()
        {
            using var file = new Database(null);
            file.Seed();
            var first = new FormatException("the caller's documents end here");
            var release = new IOException("injected close failure");
            using var engine = new SharedEngine(Sharing(file, false));
            engine.OwnershipStage = stage => { if (stage == "before-connection-close") throw release; };
            IEnumerable<BsonDocument> Input()
            {
                engine.Dispose();
                throw first;
#pragma warning disable CS0162
                yield break;
#pragma warning restore CS0162
            }

            var failure = Record.Exception(() => engine.Insert("rows", Input(), BsonAutoId.Int32));

            failure.Should().BeSameAs(first);
            Attached(failure, release, ReleaseKey);
        }

        /// <summary>Closes the file of an export on every platform, also when its buffered text cannot be written.</summary>
        [Fact]
        public void Failed_close_of_an_export_is_attached_and_closes_the_file()
        {
            using var file = new TempFile();
            var first = new FormatException("the source failed");
            using var target = new FileStream(file.Filename, FileMode.Create);
            var disk = Output.Close(target, first);
            Attached(first, disk, "LiteDB.OutputFile");
            target.CanWrite.Should().BeFalse();
            Record.Exception(() => Output.Close(target, null)).Should().BeOfType<IOException>("without another failure it is thrown");
        }

        private sealed class Output : SystemCollection
        {
            private Output() : base("$output") { }

            internal static Exception Close(FileStream target, Exception failure)
            {
                var disk = new IOException("injected full disk");
                var writer = new StreamWriter(new FullDisk(disk));
                writer.Write("buffered");
                CloseOutput(writer, target, failure);
                return disk;
            }
        }

        private sealed class FullDisk : MemoryStream
        {
            private readonly Exception _error;
            internal FullDisk(Exception error) => _error = error;
            public override void Write(byte[] buffer, int offset, int count) => throw _error;
#if NET8_0_OR_GREATER
            public override void Write(ReadOnlySpan<byte> buffer) => throw _error;
#endif
        }

        /// <summary>The commit of a transaction that a failed read ended says why, also when the release fails.</summary>
        [Theory]
        [SharedLayouts]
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

        /// <summary>The same where the connection owns the mutex itself.</summary>
        [Fact]
        public void Failed_open_is_reported_when_the_mutex_release_fails()
        {
            using var file = new Database(null);
            file.Seed();
            var first = new IOException("injected open failure");
            var release = new IOException("injected release failure");
            using (var engine = new SharedEngine(Sharing(file, false)))
            {
                var releases = 0;
                engine.SimulateOpenEngine = () => throw first;
                SharedOwnershipEvents.Releasing = mutex =>
                {
                    if (releases++ != 0) return;
                    mutex.ReleaseMutex();
                    throw release;
                };
                Exception failure;
                try { failure = Record.Exception(() => engine.Insert("rows", new[] { Row(20) }, BsonAutoId.Int32)); }
                finally
                {
                    engine.SimulateOpenEngine = null;
                    SharedOwnershipEvents.Releasing = null;
                }

                releases.Should().BeGreaterThan(0);
                failure.Should().BeSameAs(first);
                Attached(failure, release, ReleaseKey);
                engine.Insert("rows", new[] { Row(21) }, BsonAutoId.Int32);
            }
            file.Verify(21);
        }

#if NET8_0_OR_GREATER
        /// <summary>A transaction handle meets an idle tenure whose engine has stopped, and closing that fails.</summary>
        [OneFileFact]
        public void Failed_begin_on_a_stopped_tenure_reports_why_it_stopped()
        {
            using var file = new Database(null);
            file.Seed();
            var first = new IOException("injected failure");
            var release = new IOException("injected close failure");
            using (var engine = new SharedEngine(Sharing(file, true)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                engine.PinIdleLimit = engine.PinHoldLimit = TimeSpan.FromMinutes(1);
                db.GetCollection("rows").Insert(Row(20));
                ((EngineState)Field(Core(engine), "_state")).Stop(first);
                var closes = 0;
                engine.OwnershipStage = stage => { if (stage == "core-closed" && closes++ == 0) throw release; };

                var failure = Record.Exception(() => db.BeginTransaction());

                closes.Should().BeGreaterThan(0);
                failure.ToString().Should().Contain(first.Message);
                Attached(failure, release, ReleaseKey);
                db.GetCollection("rows").Insert(Row(21));
            }
            file.Verify(20, 21);
        }

        /// <summary>The database cannot be opened, and giving back the ownership fails too.</summary>
        [OneFileTheory]
        [InlineData("insert")]
        [InlineData("begin")]
        [InlineData("handle")]
        public void Failed_open_is_reported_when_the_release_fails(string call)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new IOException("injected open failure");
            var release = new IOException("injected release failure");
            using (var engine = new SharedEngine(Sharing(file, true)))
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
        [SharedLayouts("commit")]
        [SharedLayouts("rollback")]
        [SharedLayouts("dispose")]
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
