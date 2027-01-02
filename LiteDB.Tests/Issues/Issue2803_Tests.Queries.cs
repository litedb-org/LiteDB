using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>The end of a failed query or export fails as well.</summary>
    public partial class Issue2803_Tests
    {
        /// <summary>A callback of the mapper handles an error of its own call: the failed end belongs to the error of the callback.</summary>
        [Fact]
        public void Failed_end_is_attached_to_the_error_that_the_caller_gets()
        {
            using var file = new Database(null);
            file.Seed();
            var release = new InvalidOperationException("injected end");
            var first = new InvalidOperationException("injected callback failure");
            Exception handled = null;
            using var engine = new LiteEngine(file.Settings());
            RegisterEndless(engine, "$endless", release);
            LiteDatabase db = null;
            var mapper = new BsonMapper();
            mapper.RegisterType<Throws>(value => throw first, value =>
            {
                handled = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
                throw first;
            });
            db = new LiteDatabase(engine, mapper, disposeOnClose: false);
            using (db)
            {
                var failure = Record.Exception(() => db.GetCollection<Throws>("$endless").FindAll().ToList());

                failure.Should().BeSameAs(first);
                Attached(first, release, "LiteDB.QueryRelease");
                handled.Should().NotBeNull();
                handled.Data.Count.Should().Be(0);
            }
        }

        /// <summary>The export writes its buffered rows when it closes the file, which fails again on a full disk. Only Linux has one: see the next tests for the others.</summary>
        [FullDiskTheory]
        [InlineData("json")]
        [InlineData("csv")]
        public void Failed_export_to_a_full_disk_reports_why_the_query_failed(string format)
        {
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

        public sealed class FullDiskTheoryAttribute : TheoryAttribute
        {
            public FullDiskTheoryAttribute()
            {
                if (!File.Exists("/dev/full")) Skip = "Only Linux has a file that is always full.";
            }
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
    }
}
