using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>Several threads end the same engine: Disposes beside and inside its maintenance, and a commit that a rebuild overtakes.</summary>
    [Collection("DirectProcessHost")]
    public class RebuildBesideDispose_Tests : IDisposable
    {
        private const int Limit = 30000;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-beside-dispose-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "data.db");
        private string Marker => Path.Combine(_directory, "data-rebuild.db");

        public RebuildBesideDispose_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            RebuildService.SimulateInstallFailure = null;
            WindowsFileRelease.DeleteDirectory(_directory);
        }

        /// <summary>
        /// Another thread's Dispose waits for the maintenance when a callback of that disposes as well: it must not wait
        /// for the other thread. Without a file there is no host, and the close waits for the lock of the stream.
        /// </summary>
        [Theory]
        [InlineData("rebuild")]
        [InlineData("rebuild, in its open")]
        [InlineData("checkpoint")]
        [InlineData("checkpoint of a stream")]
        public void A_dispose_in_a_callback_does_not_wait_for_a_dispose_that_waits_for_the_call(string during)
        {
            var log = new CallbackLog();
            var settings = during == "checkpoint of a stream"
                ? new EngineSettings { DataStream = new MemoryStream(), LogStream = log }
                : new EngineSettings { Filename = Filename, LogStream = log };
            Action opened = null;
            settings.OpenValidated = () => Interlocked.Exchange(ref opened, null)?.Invoke();
            var engine = new LiteEngine(settings);
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            var state = engine.State;
            Thread other = null;
            Action callback = () =>
            {
                other = Start(engine.Dispose);
                SpinWait.SpinUntil(() => (other.ThreadState & ThreadState.WaitSleepJoin) != 0, Limit).Should().BeTrue();
                Thread.Sleep(100);
                engine.Dispose();
            };
            if (during == "rebuild, in its open") opened = callback;
            else log.Callback = callback;
            var call = Start(() => Record.Exception(() => { if (during.StartsWith("rebuild")) engine.Rebuild(); else engine.Checkpoint(); }));
            call.Join(Limit).Should().BeTrue();
            (opened ?? log.Callback).Should().BeNull();
            other.Join(Limit).Should().BeTrue();
            state.Disposed.Should().BeTrue();
            Action use = () => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32);
            use.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
        }

        /// <summary>A Dispose that returned says that the files are free, also when a callback's Dispose came first.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_second_dispose_waits_until_the_maintenance_gave_the_files_back(bool checkpoint)
        {
            var log = new CallbackLog();
            var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            using var disposed = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            log.Callback = () => { engine.Dispose(); disposed.Set(); goOn.Wait(Limit); };
            var call = Start(() => Record.Exception(() => { if (checkpoint) engine.Checkpoint(); else engine.Rebuild(); }));
            disposed.Wait(Limit).Should().BeTrue();
            var free = false;
            var second = Start(() =>
            {
                engine.Dispose();
                if (!goOn.IsSet) return;
                WindowsFileRelease.Retry(() => new FileStream(Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
                free = true;
            });
            second.Join(300).Should().BeFalse();
            goOn.Set();
            call.Join(Limit).Should().BeTrue();
            second.Join(Limit).Should().BeTrue();
            free.Should().BeTrue();
        }

        /// <summary>The rebuild can need the stream whose lock the further Dispose holds, or be another connection's.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_dispose_that_the_rebuild_can_need_does_not_wait_for_it(bool closedBefore)
        {
            var log = new MemoryStream();
            using var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = closedBefore ? null : log });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            var closed = engine;
            if (closedBefore)
            {
                closed = new LiteEngine(new EngineSettings { Filename = Filename });
                closed.Dispose();
            }
            bool? returned = null;
            RebuildService.SimulateInstallFailure = phase =>
            {
                if (phase != "after-temp-install") return;
                if (!closedBefore) engine.Dispose();
                returned = Start(() => { lock (log) closed.Dispose(); }).Join(Limit);
            };
            Record.Exception(() => engine.Rebuild());
            returned.Should().BeTrue();
        }

        /// <summary>
        /// A commit is saved and tries its automatic checkpoint. A rebuild that fails and cannot open the database again
        /// takes the engine away: that is no reason to report the commit as failed.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_saved_commit_that_a_failed_rebuild_overtakes_is_reported_as_saved(bool markerStays)
        {
            using (var engine = new LiteEngine(new EngineSettings { Filename = Filename }))
            {
                engine.Pragma(Pragmas.CHECKPOINT, 1);
                engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
                var gate = (TransactionGate)Field(Field(engine, "_locker"), "_transaction");
                var monitor = Field(gate, "_sync");
                // The reader keeps the checkpoint of the commit in its wait for the files.
                var reader = engine.Query("rows", new Query());
                reader.Read().Should().BeTrue();
                Exception insert = null, rebuild;
                using var waits = new ManualResetEventSlim();
                gate.ExclusiveWaitBegun = waits.Set;
                var commit = Start(() => insert = Record.Exception(() => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32)));
                waits.Wait(Limit).Should().BeTrue();
                gate.ExclusiveWaitBegun = null;
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase == "after-temp-install" || markerStays && phase == "before-recovery-marker-delete") throw new IOException("injected " + phase);
                };
                // The commit's thread gets no turn from the first moment of the close until the rebuild has failed.
                engine.State.CloseBegun = () => Monitor.Enter(monitor);
                lock (monitor)
                {
                    reader.Dispose();
                    rebuild = Record.Exception(() => engine.Rebuild());
                    Monitor.Exit(monitor);
                }
                commit.Join(Limit).Should().BeTrue();
                RebuildService.SimulateInstallFailure = null;
                rebuild.Should().BeOfType<IOException>().Which.Data.Contains(RebuildService.ReopenErrorDataKey).Should().Be(markerStays);
                insert.Should().BeNull();
                // Later calls still say why the connection is closed.
                var read = Record.Exception(() => { using var rows = engine.Query("rows", new Query()); });
                if (markerStays)
                {
                    read.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.REBUILD_INCOMPLETE);
                    engine.State.ClosedUnderCall(read).Should().BeFalse("that error is not a cut-off call");
                }
                else read.Should().BeNull();
            }
            if (markerStays) File.Delete(Marker);
            using var cold = new LiteDatabase(Filename);
            cold.GetCollection("rows").Count().Should().Be(2);
        }

        private static object Field(object source, string name) =>
            source.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(source);

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["payload"] = new string('x', 500) };

        private static Thread Start(Action action)
        {
            var thread = new Thread(() => action()) { IsBackground = true };
            thread.Start();
            return thread;
        }

        private sealed class CallbackLog : MemoryStream
        {
            /// <summary>Runs in the next call that writes, once.</summary>
            internal Action Callback;

            private void Call()
            {
                var callback = Callback;
                Callback = null;
                callback?.Invoke();
            }

            public override void Flush() { this.Call(); base.Flush(); }
            public override void Write(byte[] buffer, int offset, int count) { this.Call(); base.Write(buffer, offset, count); }
            public override void SetLength(long value) { this.Call(); base.SetLength(value); }
        }
    }
}
