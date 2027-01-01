#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Internals;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    // One-file Shared: the writer's tenure and the final close, when one of them ends in an unusual way.
    public partial class Issue3047FailedClose_Tests
    {
        /// <summary>
        /// The tenure's own thread closes the engine, and is done before Dispose begins to wait for it. The report is still
        /// raised by the thread of the Dispose, before that or the call around it returns.
        /// </summary>
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Report_never_comes_after_Dispose_returned(bool insideCall)
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            Thread raisedOn = null;
            events.Raised = () => raisedOn = Thread.CurrentThread;
            var waits = 0;
            var engine = OptedOutEngine(file);
            engine.OwnershipStage = stage =>
            {
                if (stage != "dispose-waits-for-pin") return;
                waits++;
                Thread.Sleep(500);
            };
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            using (FailEverySync(file))
            {
                if (insideCall) Record.Exception(() => engine.Insert("rows", DisposeInside(), BsonAutoId.Int32));
                else engine.Dispose();
            }
            waits.Should().Be(1);
            events.All.Should().ContainSingle().Which.Id.Should().Be(7);
            raisedOn.Should().BeSameAs(Thread.CurrentThread);

            IEnumerable<BsonDocument> DisposeInside()
            {
                engine.Dispose();
                yield return Row(2);
            }
        }

        // The writer's tenure ends by Dispose only, however slow the machine is.
        private static SharedEngine OptedOutEngine(Database file)
        {
            var settings = file.Settings();
            settings.SharedOneFile = true;
            settings.SharedLinger = 0;
            settings.DurableCommits = false;
            return new SharedEngine(settings) { PinIdleLimit = SharedOneFilePublicationFixture.LongIdle };
        }

        /// <summary>The writer thread ended after its call, not inside it: its commit is complete, so the close completes too.</summary>
        [Fact]
        public void Writer_thread_that_exited_after_its_call_does_not_stop_the_final_checkpoint()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            for (var round = 1; round <= 10; round++)
            {
                var db = OpenOptedOut(file);
                var writer = new Thread(() => db.GetCollection("rows").Insert(Row(round)));
                writer.Start();
                writer.Join();
                db.Dispose();
                events.All.Should().BeEmpty("round {0}", round);
                (File.Exists(file.Log) ? new FileInfo(file.Log).Length : 0).Should().Be(0, "round {0}", round);
            }
            file.VerifyDataFileAlone(Enumerable.Range(0, 11).ToArray());
        }

        /// <summary>The database was moved away by its owner. There is nothing to checkpoint into, and that is no failure.</summary>
        [UnixFact]
        public void Shared_dispose_after_the_files_were_moved_reports_nothing()
        {
            if (NeedsOneFile("shared")) return;
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = file.Open("shared");
            db.GetCollection("rows").Insert(Row(1));
            File.Move(file.Filename, file.Filename + ".moved");
            File.Move(file.Log, file.Log + ".moved");
            db.Dispose();
            events.All.Select(report => report.Type + report.Message).Should().BeEmpty();
            File.Exists(file.Filename).Should().BeFalse();
            File.Move(file.Filename + ".moved", file.Filename, overwrite: true);
            File.Move(file.Log + ".moved", file.Log, overwrite: true);
            file.VerifyRows(0, 1);
        }

        /// <summary>
        /// A failed tenure was reported. When the next opens fail too, that is still the one failure: what they met is
        /// what the first one left.
        /// </summary>
        [OneFileFact]
        public void Opens_that_fail_after_a_reported_failure_add_no_report()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var db = OpenOptedOut(file);
            db.GetCollection("rows").Insert(Row(1));
            using (FailEverySync(file))
            {
                WaitFor(() => events.All.Length != 0).Should().BeTrue("the idle tenure ends");
                Action insert = () => db.GetCollection("rows").Insert(Row(2));
                insert.Should().Throw<IOException>();
                insert.Should().Throw<IOException>();
                db.Dispose();
            }
            events.All.Should().ContainSingle().Which.Id.Should().Be(7);
            file.VerifyAtLeast(0);
        }

        /// <summary>Dispose waits 10 seconds for an idle tenure that hangs while it ends. What failed is then reported when the holder goes on.</summary>
        [OneFileFact]
        public void Dispose_that_stopped_waiting_leaves_the_report_to_the_holder()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            using var goOn = new ManualResetEventSlim();
            using var ending = new ManualResetEventSlim();
            Thread raisedOn = null;
            events.Raised = () => raisedOn = Thread.CurrentThread;
            var db = OpenOptedOut(file);
            db.GetCollection("rows").Insert(Row(1));
            SharedMutexPin.TenureReleaseStage = () =>
            {
                ending.Set();
                goOn.Wait(TimeSpan.FromSeconds(60));
            };
            try
            {
                using (FailEverySync(file)) ending.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                db.Dispose();
                events.All.Should().BeEmpty("the holder still closes");
            }
            finally
            {
                SharedMutexPin.TenureReleaseStage = null;
                goOn.Set();
            }
            WaitFor(() => events.All.Length != 0).Should().BeTrue();
            db.Dispose();
            events.All.Should().ContainSingle().Which.Id.Should().Be(7);
            raisedOn.Should().NotBeSameAs(Thread.CurrentThread);
            file.VerifyAtLeast(0);
        }

        /// <summary>The report names what stopped the engine, not the error that later calls get because of it.</summary>
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Dispose_names_what_stopped_the_shared_engine(bool damaged)
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var settings = file.Settings();
            settings.SharedOneFile = true;
            settings.SharedLinger = 0;
            var engine = new SharedEngine(settings) { PinIdleLimit = SharedOneFilePublicationFixture.LongIdle };
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            var stop = damaged ? (Exception)LiteException.InvalidDatafileState("damaged by the test") : new IOException(Failure);
            SharedOneFilePublicationFixture.State(SharedOneFilePublicationFixture.Core(engine)).Handle(stop);
            engine.Dispose();
            var report = events.All.Should().ContainSingle().Subject;
            report.Type.Should().Be(stop.GetType().FullName);
            report.Message.Should().Be(stop.Message);
        }
    }
}
#endif
