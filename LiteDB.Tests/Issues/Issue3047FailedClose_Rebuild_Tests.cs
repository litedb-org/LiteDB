using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    // Closes inside the maintenance of a Direct connection (#1958 together with #3047).
    public partial class Issue3047FailedClose_Tests
    {
        /// <summary>
        /// The engine closed cleanly, the rebuild failed, and the engine did not get as far as its files when it was opened
        /// again. The caller has both errors. No close failed, and no log is left.
        /// </summary>
        [Fact]
        public void A_rebuild_that_cannot_open_the_file_again_reports_no_failed_close()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            byte[] header = null;
            using (var engine = new LiteEngine(file.Settings()))
            {
                engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase == "after-source-backup") throw new IOException(Failure);
                    if (phase == "before-recovery-marker-delete") header = SwapHeader(file.Filename, new byte[64]);
                };
                try { Record.Exception(() => engine.Rebuild()).Should().BeOfType<IOException>().Which.Data.Contains(RebuildService.ReopenErrorDataKey).Should().BeTrue(); }
                finally { RebuildService.SimulateInstallFailure = null; }
            }
            events.All.Should().BeEmpty();
            SwapHeader(file.Filename, header);
            file.VerifyRows(0, 1);
        }

        /// <summary>
        /// A callback disposes the connection inside its checkpoint, whose end then closes the engine. The listener hears
        /// of the failure when the files are free: it may open the database, also on another thread.
        /// </summary>
        [Fact]
        public void Listener_runs_after_the_maintenance_that_a_nested_Dispose_leaves_the_close_to()
        {
            using var file = new Database(null);
            using var events = new CloseEvents(file.Filename);
            var free = false;
            events.Raised = () => free = OpensOnAnotherThread(file, "direct");
            var log = new DisposingLog();
            var settings = file.Settings();
            settings.LogStream = log;
            var engine = new LiteEngine(settings);
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            engine.SimulateDataWriteFail = page => throw new IOException(Failure);
            log.Flushing = engine.Dispose;
            Record.Exception(() => engine.Checkpoint()).Should().NotBeNull();
            log.Flushing.Should().BeNull("the callback ran");
            events.All.Should().NotBeEmpty();
            free.Should().BeTrue();
        }

        private sealed class DisposingLog : MemoryStream
        {
            internal Action Flushing;
            public override void Flush() => Interlocked.Exchange(ref Flushing, null)?.Invoke();
        }

        /// <summary>Writes the first bytes of the file and returns the ones they replace.</summary>
        private static byte[] SwapHeader(string filename, byte[] bytes)
        {
            using var file = new FileStream(filename, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            var previous = new byte[bytes.Length];
            file.Read(previous, 0, previous.Length).Should().Be(previous.Length);
            file.Position = 0;
            file.Write(bytes, 0, bytes.Length);
            return previous;
        }
    }
}
