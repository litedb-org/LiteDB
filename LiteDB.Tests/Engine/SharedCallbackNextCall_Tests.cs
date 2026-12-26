#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A ReadTransform callback of an open ForUpdate result makes a call on the same connection. The result keeps the
    /// Shared ownership until the read has returned, so a call that needs a new one is refused and does not wait for it.
    /// </summary>
    public class SharedCallbackNextCall_Tests
    {
        private static BsonDocument Row(int id, int length = 10) => new BsonDocument { ["_id"] = id, ["p"] = new string('x', length) };

        private static object Next(SharedEngine engine, string call)
        {
            switch (call)
            {
                case "insert": return engine.Insert("large", new[] { Row(1001) }, BsonAutoId.Int32);
                case "query": using (var reader = engine.Query("large", new Query())) return reader.Read();
                case "for update": using (var reader = engine.Query("large", new Query { ForUpdate = true })) return reader.Read();
                case "pragma": return engine.Pragma("USER_VERSION");
                case "begin": return engine.BeginTrans();
                case "checkpoint": return engine.Checkpoint();
                case "handle": using (engine.BeginHandle()) return true;
                default: throw new ArgumentException(call);
            }
        }

        private static IBsonDataReader _leased;

        // The callback runs once. pinned: an ordinary result is open and a write was made, so two-file Shared has a pin too.
        private static void InCallback(TempFile file, bool oneFile, bool pinned, Action<SharedEngine> callback, Action<SharedEngine> after = null)
        {
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = file.Filename })))
                db.GetCollection("large").Insert(Enumerable.Range(1, 400).Select(id => Row(id, 5000)));
            SharedEngine engine = null;
            var active = false;
            var calls = 0;
            var settings = new EngineSettings { Filename = file.Filename, SharedOneFile = oneFile };
            settings.ReadTransform = (_, value) =>
            {
                if (active && calls++ == 0) callback(engine);
                return value;
            };
            engine = new SharedEngine(settings);
            Exception failure = null;
            var reading = new Thread(() =>
            {
                try
                {
                    using (var leased = pinned ? engine.Query("large", new Query()) : null)
                    {
                        leased?.Read();
                        _leased = leased;
                        if (pinned) engine.Insert("small", new[] { Row(1) }, BsonAutoId.Int32);
                        try
                        {
                            using var reader = engine.Query("large", new Query { ForUpdate = true });
                            reader.Read();
                            active = true;
                            while (reader.Read()) { }
                        }
                        catch (Exception) when (after == null) { } // the callback has stopped or closed the core
                    }
                    after?.Invoke(engine);
                }
                catch (Exception error) { failure = error; }
            }) { IsBackground = true };
            reading.Start();
            // Not disposed after a hang: that would wait for the same thread.
            reading.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("the next call must not wait for the read that it is part of");
            failure.Should().BeNull();
            calls.Should().BeGreaterThan(0);
            engine.Dispose();
        }

        private static LiteEngine Core(SharedEngine engine) =>
            (LiteEngine)typeof(SharedEngine).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);

        public static TheoryData<bool, bool, string> Calls()
        {
            var data = new TheoryData<bool, bool, string>();
            foreach (var (oneFile, pinned) in new[] { (true, false), (false, true), (false, false) })
                foreach (var call in new[] { "insert", "query", "for update", "pragma", "begin", "checkpoint", "handle" })
                    data.Add(oneFile, pinned, call);
            return data;
        }

        [Theory]
        [MemberData(nameof(Calls))]
        public void The_next_call_after_a_failure_that_stopped_the_core_ends_at_once(bool oneFile, bool pinned, string call)
        {
            if (oneFile && !SharedMemoryAuthority.IsPlatformQualified) return; // 32-bit Windows
            using var file = new TempFile();
            var clock = new Stopwatch();
            Exception first = null;
            InCallback(file, oneFile, pinned, engine =>
            {
                var core = Core(engine);
                core.SimulateDiskReadFail = core.SimulateDiskWriteFail = _ => throw new IOException("first");
                first = Record.Exception(() => engine.Insert("large", new[] { Row(1000, 20000) }, BsonAutoId.Int32));
                Thread.Sleep(100); // the holder of the pin has seen the failure
                clock.Start();
                Record.Exception(() => Next(engine, call));
                clock.Stop();
            });
            first.Should().NotBeNull();
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("large").Count().Should().Be(400);
        }

        /// <summary>The result is part of an explicit transaction, which the failure ends: its writes are lost, and the commit says so.</summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public void The_transaction_around_the_result_can_be_completed_after_such_a_failure(bool oneFile, bool commit)
        {
            if (oneFile && !SharedMemoryAuthority.IsPlatformQualified) return; // 32-bit Windows
            using var file = new TempFile();
            Exception completion = null;
            var reached = false;
            using (var db = new LiteDatabase(file.Filename)) db.GetCollection("large").Insert(Enumerable.Range(1, 400).Select(id => Row(id, 5000)));
            SharedEngine engine = null;
            var active = false;
            var settings = new EngineSettings { Filename = file.Filename, SharedOneFile = oneFile };
            settings.ReadTransform = (_, value) =>
            {
                if (!active) return value;
                active = false;
                var core = Core(engine);
                core.SimulateDiskReadFail = core.SimulateDiskWriteFail = _ => throw new IOException("first");
                Record.Exception(() => engine.Insert("large", new[] { Row(1000, 20000) }, BsonAutoId.Int32));
                Thread.Sleep(100);
                completion = Record.Exception(() => commit ? engine.Commit() : engine.Rollback());
                reached = true;
                return value;
            };
            engine = new SharedEngine(settings);
            var reading = new Thread(() =>
            {
                engine.BeginTrans();
                engine.Insert("small", new[] { Row(1) }, BsonAutoId.Int32);
                Record.Exception(() =>
                {
                    using var reader = engine.Query("large", new Query());
                    reader.Read();
                    active = true;
                    while (reader.Read()) { }
                });
            }) { IsBackground = true };
            reading.Start();
            reading.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("the completion must not wait for the read that it is part of");
            reached.Should().BeTrue();
            if (commit) completion.Should().BeOfType<IOException>();
            else completion.Should().BeNull();
            engine.Query("small", new Query()).ToList().Should().BeEmpty();
            engine.Dispose();
        }

        /// <summary>The last ordinary result of the thread ends the pin of two-file Shared.</summary>
        [Fact]
        public void The_other_result_can_be_disposed_after_such_a_failure()
        {
            using var file = new TempFile();
            Exception dispose = null;
            InCallback(file, oneFile: false, pinned: true, engine =>
            {
                var core = Core(engine);
                core.SimulateDiskReadFail = core.SimulateDiskWriteFail = _ => throw new IOException("first");
                Record.Exception(() => engine.Insert("large", new[] { Row(1000, 20000) }, BsonAutoId.Int32));
                Thread.Sleep(100);
                dispose = Record.Exception(() => _leased.Dispose());
            });
            dispose.Should().BeNull();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_write_after_a_dispose_says_that_the_connection_is_closed(bool oneFile)
        {
            if (oneFile && !SharedMemoryAuthority.IsPlatformQualified) return; // 32-bit Windows
            using var file = new TempFile();
            Exception next = null;
            InCallback(file, oneFile, pinned: false, engine =>
            {
                engine.Dispose();
                next = Record.Exception(() => Next(engine, "insert"));
            });
            next.Should().BeOfType<ObjectDisposedException>();
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public void A_transaction_handle_is_refused_at_once(bool oneFile, bool pinned)
        {
            if (oneFile && !SharedMemoryAuthority.IsPlatformQualified) return; // 32-bit Windows
            using var file = new TempFile();
            Exception next = null;
            var clock = new Stopwatch();
            InCallback(file, oneFile, pinned, engine =>
            {
                clock.Start();
                next = Record.Exception(() => Next(engine, "handle"));
                clock.Stop();
            }, after: engine => Next(engine, "handle"));
            next.Should().BeOfType<InvalidOperationException>();
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        }

        /// <summary>The result has a transaction, so a Rebuild is refused before it closes anything.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_refused_rebuild_leaves_the_result_and_the_next_write_alone(bool oneFile)
        {
            if (oneFile && !SharedMemoryAuthority.IsPlatformQualified) return; // 32-bit Windows
            using var file = new TempFile();
            Exception rebuild = null, next = null;
            InCallback(file, oneFile, pinned: false, engine =>
            {
                rebuild = Record.Exception(() => engine.Rebuild(new RebuildOptions()));
                Thread.Sleep(100);
                next = Record.Exception(() => Next(engine, "insert"));
            }, after: engine => engine.Query("large", new Query()).ToList().Should().HaveCount(401));
            rebuild.Should().NotBeNull();
            next.Should().BeNull();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_refused_rebuild_leaves_the_explicit_transaction_open(bool oneFile)
        {
            if (oneFile && !SharedMemoryAuthority.IsPlatformQualified) return; // 32-bit Windows
            using var file = new TempFile();
            using (var engine = new SharedEngine(new EngineSettings { Filename = file.Filename, SharedOneFile = oneFile }))
            {
                engine.BeginTrans().Should().BeTrue();
                engine.Insert("a", new[] { Row(1) }, BsonAutoId.Int32);
                Record.Exception(() => engine.Rebuild(new RebuildOptions())).Should().NotBeNull();
                Thread.Sleep(100);
                engine.Commit().Should().BeTrue();
            }
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("a").Count().Should().Be(1);
        }
    }
}
#endif
