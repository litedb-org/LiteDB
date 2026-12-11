using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;
#if NET8_0_OR_GREATER
using LiteDB.Internals;
#endif

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A streamed result of an explicit transaction is released (by another thread or by the
    /// abandoned-result reaper) or read on another thread while its owner thread is inside a
    /// transaction completion: after the engine released the transaction and before the facade
    /// ended it. Only the owner thread may end the facade transaction. On the lease-file path its
    /// mutex recursion belongs to that thread, and a release on another thread is ignored, so the
    /// recursion used to leak and every other writer blocked for as long as the owner lived.
    /// </summary>
    [Collection(nameof(SharedAbandonedReaderCollection))]
    public class SharedForeignResultReconcile_Tests
    {
        public enum Window { Rollback, Commit, ImplicitAbort, Dispose }

        public enum Actor { Dispose, Reaper, Read }

        public static TheoryData<Window, Actor> Cases()
        {
            var data = new TheoryData<Window, Actor>();
            foreach (Window window in Enum.GetValues(typeof(Window)))
            foreach (Actor actor in Enum.GetValues(typeof(Actor)))
                data.Add(window, actor);
            return data;
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public void Lease_file_result_released_off_thread_during_completion_returns_ownership_once(Window window, Actor actor)
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file.Filename);
            Run(new EngineSettings { Filename = file.Filename, SharedOneFile = false }, window, actor);
        }

#if NET8_0_OR_GREATER
        [OneFileTheory]
        [MemberData(nameof(Cases))]
        public void One_file_result_released_off_thread_during_completion_returns_ownership_once(Window window, Actor actor)
        {
            using var files = new SharedOneFilePublicationFixture();
            Run(files.Settings, window, actor);
        }
#endif

        /// <summary>
        /// Public API only: another thread reads the transaction's streamed result and its
        /// ReadTransform stops the core. The facade transaction must stay with its owner thread,
        /// whose next completion ends it, instead of being ended on the reading thread.
        /// </summary>
#if NET8_0_OR_GREATER
        [OneFileFact]
        public void Core_stopped_by_an_off_thread_read_leaves_the_one_file_transaction_to_its_owner() =>
            this.Core_stopped_by_an_off_thread_read_leaves_the_transaction_to_its_owner(oneFile: true);
#endif

        [Theory]
        [InlineData(false)]
        public void Core_stopped_by_an_off_thread_read_leaves_the_transaction_to_its_owner(bool oneFile)
        {
#if NET8_0_OR_GREATER
            using var files = oneFile ? new SharedOneFilePublicationFixture() : null;
#endif
            using var file = new TempFile();
            if (!oneFile) SharedAbandonedReader_Tests.Seed(file.Filename);
            Thread stopper = null;
            // One delegate: every facade of a physical database must use the same transform.
            Func<string, BsonValue, BsonValue> stopping = (_, row) =>
            {
                if (ReferenceEquals(Thread.CurrentThread, Volatile.Read(ref stopper))) throw new IOException("read stopped the core");
                return row;
            };
            EngineSettings Settings(bool transform)
            {
#if NET8_0_OR_GREATER
                var settings = oneFile ? files.Settings : new EngineSettings { Filename = file.Filename, SharedOneFile = false };
#else
                var settings = new EngineSettings { Filename = file.Filename, SharedOneFile = false };
#endif
                if (transform) settings.ReadTransform = stopping;
                return settings;
            }

            var engine = new SharedEngine(Settings(transform: true));
            try
            {
                engine.BeginTrans().Should().BeTrue();
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                var reader = engine.Query("docs", new Query());
                reader.Should().BeOfType<SharedDataReader>("the result must stream beyond the buffering budget");
                reader.Read().Should().BeTrue();

                Exception read = null;
                var thread = new Thread(() => read = Record.Exception(() => reader.Read())) { IsBackground = true };
                Volatile.Write(ref stopper, thread);
                thread.Start();
                thread.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
                read.Should().BeOfType<IOException>("the off-thread read must actually stop the core");

                // The owner completes its own transaction, which the stopped core already
                // discarded: rolling it back rolls back nothing, as on the stopping thread.
                engine.Rollback().Should().BeFalse();
                engine.Rollback().Should().BeFalse("terminal cleanup is repeatable");
                reader.Dispose();
                AssertReleased(engine, oneFile);
                // A peer facade of the same physical database must use the same settings.
                AssertPeerWrites(Settings(transform: true));
                AssertOwnerContinues(engine);
            }
            finally { engine.Dispose(); }
            VerifyFinal(Settings(transform: false), committed: false, disposed: false);
        }

        private static void Run(EngineSettings settings, Window window, Actor actor)
        {
            var oneFile = settings.SharedOneFile;
            var engine = new SharedEngine(settings);
            var holder = new Holder();
            try
            {
                engine.BeginTrans().Should().BeTrue();
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                Open(engine, holder);
                // Commit refuses open cursors: a result drained to its end closed its cursor
                // but, until disposed, still holds its ownership through the completion.
                if (window == Window.Commit) holder.Drain();

                var fired = 0;
                Action fire = () =>
                {
                    if (Interlocked.Exchange(ref fired, 1) != 0) return;
                    holder.Fire(actor, wait: window == Window.Dispose ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(10));
                };
                Arm(engine, window, fire);
                Exception error;
                try
                {
                    error = Record.Exception(() =>
                    {
                        switch (window)
                        {
                            case Window.Rollback: engine.Rollback().Should().BeTrue(); break;
                            case Window.Commit: engine.Commit().Should().BeTrue(); break;
                            case Window.ImplicitAbort: engine.Insert("other", Failing(), BsonAutoId.Int32); break;
                            case Window.Dispose: engine.Dispose(); break;
                        }
                    });
                }
                finally { Disarm(engine); }

                fired.Should().Be(1, "the off-thread release must arrive inside the completion");
                if (window == Window.ImplicitAbort) error.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("input failed");
                else error.Should().BeNull();
                holder.Thread.Join(TimeSpan.FromSeconds(10)).Should().BeTrue("the off-thread release must not wait for a leaked ownership");
                if (window != Window.Dispose)
                    holder.CompletedInWindow.Should().BeTrue("the release must run inside the completion window, not after it");
                if (actor == Actor.Read)
                {
                    // A read racing the completion may observe the ended transaction, or the
                    // disposed connection; it must not stop or leak anything.
                    if (holder.Error != null && window == Window.Dispose) holder.Error.Should().BeOfType<ObjectDisposedException>();
                    else if (holder.Error != null) holder.Error.Should().BeOfType<LiteException>();
                    holder.Reader.Dispose();
                }
                else holder.Error.Should().BeNull();

                if (window == Window.ImplicitAbort) engine.Rollback().Should().BeFalse("the failed operation already ended the transaction");
                if (window != Window.Dispose)
                {
                    AssertReleased(engine, oneFile);
                    AssertPeerWrites(settings);
                    AssertOwnerContinues(engine);
                }
                else AssertPeerWrites(settings);
            }
            finally
            {
                engine.Dispose();
                holder.Reader = null;
                SharedAbandonedReader_Tests.Collect();
            }
            VerifyFinal(settings, committed: window == Window.Commit, disposed: window == Window.Dispose);
        }

        private static System.Collections.Generic.IEnumerable<BsonDocument> Failing()
        {
            yield return new BsonDocument { ["_id"] = 2 };
            throw new InvalidOperationException("input failed");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Open(SharedEngine engine, Holder holder)
        {
            var reader = engine.Query("docs", new Query());
            reader.Should().BeOfType<SharedDataReader>("the result must stream beyond the buffering budget");
            reader.Read().Should().BeTrue();
            // The reaper's own dispatch, onto a thread the test can observe.
            var cleanup = (SharedReaderCleanup)typeof(SharedDataReader).GetField("_cleanup", Any).GetValue(reader);
            cleanup.DispatchOverride = (callback, state) =>
            {
                var thread = new Thread(() => callback(state)) { IsBackground = true, Name = "reaper dispatch" };
                thread.Start();
                Volatile.Write(ref holder.Dispatched, thread);
                return true;
            };
            holder.Reader = reader;
        }

        private sealed class Holder
        {
            public IBsonDataReader Reader;
            public Thread Dispatched;
            public Thread Thread;
            public Exception Error;
            public bool CompletedInWindow;

            public void Fire(Actor actor, TimeSpan wait)
            {
                switch (actor)
                {
                    case Actor.Dispose:
                        this.Start(() => this.Reader.Dispose());
                        break;
                    case Actor.Read:
                        this.Start(() => this.Reader.Read());
                        break;
                    case Actor.Reaper:
                        this.Abandon();
                        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                        while (Volatile.Read(ref this.Dispatched) == null && DateTime.UtcNow < deadline)
                        {
                            SharedAbandonedReader_Tests.Collect();
                            SharedReaderCleanup.Drain();
                        }
                        this.Thread = Volatile.Read(ref this.Dispatched) ?? throw new InvalidOperationException("the reaper did not dispatch the abandoned result");
                        break;
                }
                this.CompletedInWindow = this.Thread.Join(wait);
            }

            private void Start(Action action)
            {
                this.Thread = new Thread(() => this.Error = Record.Exception(action)) { IsBackground = true };
                this.Thread.Start();
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private void Abandon() => this.Reader = null;

            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Drain() { while (this.Reader.Read()) { } }
        }

        private static readonly BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static object Field(object value, Type type, string name) => type.GetField(name, Any).GetValue(value);

        private static void Arm(SharedEngine engine, Window window, Action fire)
        {
            if (window == Window.Dispose)
            {
                // After the final close discarded the transaction, before the facade ends it.
                engine.OwnershipStage = stage => { if (stage == "core-closed") fire(); };
                return;
            }
            var core = (LiteEngine)Field(engine, typeof(SharedEngine), "_engine");
            core.Should().NotBeNull("the explicit transaction keeps its core open");
            var monitor = (TransactionMonitor)Field(core, typeof(LiteEngine), "_monitor");
            monitor.AfterTransactionExit = fire;
        }

        private static void Disarm(SharedEngine engine)
        {
            engine.OwnershipStage = null;
            var core = (LiteEngine)Field(engine, typeof(SharedEngine), "_engine");
            if (core != null) ((TransactionMonitor)Field(core, typeof(LiteEngine), "_monitor")).AfterTransactionExit = null;
        }

        private static void AssertReleased(SharedEngine engine, bool oneFile)
        {
            var gate = Field(engine, typeof(SharedEngine), "_useLock");
            lock (gate)
            {
                ((bool)Field(engine, typeof(SharedEngine), "_transactionRunning")).Should().BeFalse();
                if (!oneFile)
                {
                    engine.MutexOwner.IsHeld.Should().BeFalse("the transaction's mutex recursion must be returned");
                    ((int)Field(engine, typeof(SharedEngine), "_databaseUsers")).Should().Be(0);
                }
                var pin = engine.Pin;
                if (pin != null)
                {
                    ((int)Field(pin, typeof(SharedMutexPin), "_holds")).Should().Be(0, "each hold is returned exactly once");
                    ((int)Field(pin, typeof(SharedMutexPin), "_operations")).Should().Be(0);
                }
            }
        }

        private static void AssertPeerWrites(EngineSettings settings)
        {
            using var peer = new SharedEngine(settings.Clone());
            Exception error = null;
            var write = new Thread(() => error = Record.Exception(() =>
                peer.Insert("peer", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32))) { IsBackground = true };
            write.Start();
            write.Join(TimeSpan.FromSeconds(10)).Should().BeTrue("no ownership of the completed transaction may remain");
            error.Should().BeNull();
        }

        private static void AssertOwnerContinues(SharedEngine engine)
        {
            engine.BeginTrans().Should().BeTrue();
            engine.Insert("other", new[] { new BsonDocument { ["_id"] = 3 } }, BsonAutoId.Int32);
            engine.Commit().Should().BeTrue();
        }

        private static void VerifyFinal(EngineSettings settings, bool committed, bool disposed)
        {
            using var db = new LiteDatabase(settings.Filename);
            db.GetCollection("docs").Count().Should().Be(160);
            var expected = (committed ? new[] { 1 } : new int[0]).Concat(disposed ? new int[0] : new[] { 3 });
            db.GetCollection("other").FindAll().Select(row => row["_id"].AsInt32).OrderBy(id => id).Should().Equal(expected);
            db.GetCollection("peer").FindAll().Select(row => row["_id"].AsInt32).Should().Equal(1);
        }
    }
}
