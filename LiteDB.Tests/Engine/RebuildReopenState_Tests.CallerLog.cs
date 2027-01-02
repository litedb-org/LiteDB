using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    // A caller's log stream stays when a rebuild replaces the data file, with commits of the file that is gone.
    public partial class RebuildReopenState_Tests
    {
        /// <summary>
        /// The log is cut, and then its sync fails. The error tells the caller to go on with an empty stream, so the engine
        /// must not put new commits into this one.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_log_stream_that_could_not_be_emptied_keeps_the_engine_closed(bool undone)
        {
            var log = new FailingLog();
            using (var engine = OpenWithCommitsInLog(log))
            {
                // With a failed undo it is the rebuild's own error that the caller gets.
                if (undone) Fail("after-temp-install", "before-source-rollback");
                log.Flushing = () => { if (log.Length == 0) throw new IOException("injected log failure"); };
                Action rebuild = () => engine.Rebuild();
                var error = rebuild.Should().Throw<IOException>().Which;
                error.Message.Should().Contain(undone ? "injected after-temp-install" : "injected log failure");
                error.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
                RebuildService.SimulateInstallFailure = null;
                log.Flushing = null;

                Action insert = () => engine.Insert("rows", new[] { Row(3) }, BsonAutoId.Int32);
                insert.Should().Throw<LiteException>().WithMessage("*was rebuilt*")
                    .Which.Message.Should().Contain("LogStream could not be emptied").And.Contain("injected log failure");
                log.Length.Should().Be(0);
            }
            AssertCold(null, 1, 2);
        }

        /// <summary>The undo had to leave the replacement live. It has every commit, and the old log would refuse the next open.</summary>
        [Fact]
        public void A_replacement_that_the_undo_left_live_goes_on_with_the_log_stream()
        {
            var log = new FailingLog();
            using (var engine = OpenWithCommitsInLog(log))
            {
                Fail("after-temp-install", "before-source-rollback");
                Action rebuild = () => engine.Rebuild();
                rebuild.Should().Throw<IOException>().WithMessage("injected after-temp-install")
                    .Which.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
                RebuildService.SimulateInstallFailure = null;
                engine.Insert("rows", new[] { Row(3) }, BsonAutoId.Int32);
            }
            log.Length.Should().BeGreaterThan(0, "CHECKPOINT is 0");
            using (var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false)) Ids(db).Should().Equal(1, 2, 3);
        }

        /// <summary>The original is live again: its commits are only in the log.</summary>
        [Fact]
        public void A_restored_original_keeps_its_log_stream()
        {
            var log = new FailingLog();
            using (var engine = OpenWithCommitsInLog(log))
            {
                var before = log.ToArray();
                Fail("after-temp-install");
                Record.Exception(() => engine.Rebuild()).Should().BeOfType<IOException>();
                RebuildService.SimulateInstallFailure = null;
                log.ToArray().Should().Equal(before);
                engine.Insert("rows", new[] { Row(3) }, BsonAutoId.Int32);
            }
            using (var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false)) Ids(db).Should().Equal(1, 2, 3);
        }

        private LiteEngine OpenWithCommitsInLog(FailingLog log)
        {
            var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log });
            engine.Pragma(Pragmas.CHECKPOINT, 0);
            engine.Checkpoint();
            engine.Insert("rows", new[] { Row(1), Row(2) }, BsonAutoId.Int32);
            log.Length.Should().BeGreaterThan(0);
            return engine;
        }
    }
}
