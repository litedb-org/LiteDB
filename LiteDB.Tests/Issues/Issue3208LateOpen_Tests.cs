using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A call that is about to open the data file or the log when the last database closes. The file it opens
    /// after that belongs to whoever opens the database next: on Windows the next commit could not open its
    /// log (a sharing violation), which stopped the new engine.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class Issue3208LateOpen_Tests : IDisposable
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
        private readonly TempFile _file = new TempFile();

        public void Dispose() => _file.Dispose();

        [Theory]
        [InlineData("_logPool", null)]
        [InlineData("_logPool", "secret")]
        [InlineData("_dataPool", null)]
        [InlineData("_dataPool", "secret")]
        public void Dispose_returns_only_when_no_call_opens_a_file_any_more(string file, string password)
        {
            using (var seed = this.Open(password)) seed.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            var engine = this.Open(password);
            var pool = (StreamPool)Field(Field(engine, "_disk"), file);
            // The insert opens the writer of the log, the query a reader of the data file.
            if (file == "_dataPool") Empty(pool);
            Task closing = null;
            var closedFirst = false;
            pool.BeforeOpen = () =>
            {
                pool.BeforeOpen = null;
                closing = Task.Factory.StartNew(engine.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                closedFirst = closing.Wait(TimeSpan.FromMilliseconds(500));
            };

            var error = Record.Exception(() =>
            {
                if (file == "_logPool") engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32);
                else using (var reader = engine.Query("rows", new Query())) while (reader.Read()) { }
            });

            closing.Should().NotBeNull("the call had a file to open");
            closing.Wait(Bound).Should().BeTrue("the close waits for the opening only, never for the call");
            closedFirst.Should().BeFalse("the file would be opened after Dispose returned");
            (error is LiteException { ErrorCode: LiteException.ENGINE_DISPOSED } || error is IOException && file == "_logPool")
                .Should().BeTrue("the database closed under the call, but it reported {0}", error);
            using var cold = this.Open(password);
            cold.Insert("rows", new[] { Row(3) }, BsonAutoId.Int32).Should().Be(1);
            using var saved = cold.Query("rows", new Query());
            var ids = 0;
            while (saved.Read()) ids++;
            ids.Should().Be(2, "the call that was cut off saved nothing");
        }

        [Fact]
        public void A_caller_stream_may_dispose_the_engine_while_it_is_opened()
        {
            // The preamble of an encrypted stream is read while the pool opens it.
            var data = new CallbackStream();
            using (var seed = new LiteEngine(new EngineSettings { DataStream = data, Password = "secret" }))
                seed.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            var engine = new LiteEngine(new EngineSettings { DataStream = data, Password = "secret" });
            var pool = (StreamPool)Field(Field(engine, "_disk"), "_dataPool");
            Empty(pool);
            var disposed = false;
            pool.BeforeOpen = () => data.Called = () => { data.Called = null; engine.Dispose(); disposed = true; };

            var query = Task.Factory.StartNew(() => Record.Exception(() =>
            {
                using var reader = engine.Query("rows", new Query());
                while (reader.Read()) { }
            }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            query.Wait(Bound).Should().BeTrue("the close may not wait for the open it runs in");
            disposed.Should().BeTrue();
            query.Result.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
        }

        private static void Empty(StreamPool pool)
        {
            var idle = (ConcurrentBag<Stream>)Field(pool, "_pool");
            while (idle.TryTake(out var stream)) stream.Dispose();
        }

        private sealed class CallbackStream : MemoryStream
        {
            internal Action Called;
            public override int Read(byte[] buffer, int offset, int count)
            {
                Called?.Invoke();
                return base.Read(buffer, offset, count);
            }
        }

        private LiteEngine Open(string password) => new LiteEngine(new EngineSettings { Filename = _file.Filename, Password = password });

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["payload"] = new string('x', 200) };

        private static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    }
}
