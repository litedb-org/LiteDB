using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A stream database without a log stream keeps its log in memory, and the log goes with the engine. What
    /// is saved must be in the data stream when Dispose returns, and the data stream must never need the log.
    /// Review of #3210: a running call beside Dispose lost commits, and a checkpoint beside an open result
    /// left a stream that could not be opened without the log.
    /// </summary>
    public class StreamDatabaseLog_Tests : IDisposable
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
        private const int Rows = 300;
        private readonly TempFile _file = new TempFile();
        private readonly List<Stream> _streams = new List<Stream>();
        private EngineSettings _settings;
        private LiteEngine _engine;

        public void Dispose()
        {
            _engine?.Dispose();
            foreach (var stream in _streams) stream.Dispose();
            _file.Dispose();
        }

        public static IEnumerable<object[]> Databases() =>
            from kind in new[] { "memory", "file", "memory and log" }
            from password in new[] { null, "secret" }
            select new object[] { kind, password };

        public static IEnumerable<object[]> Closes() =>
            from database in Databases()
            from commits in new[] { 1, 50 }
            from call in new[] { "write", "query" }
            select new[] { database[0], database[1], commits, call };

        [Theory]
        [MemberData(nameof(Closes))]
        public void Commits_before_Dispose_are_saved_also_beside_a_running_call(string kind, string password, int commits, string call)
        {
            this.Create(kind, password);
            using var inside = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            var seen = new List<string>();
            void Wait()
            {
                if (inside.IsSet) return;
                inside.Set();
                go.Wait(Bound);
            }
            _settings.ReadTransform = (_, value) => { if (call == "query") Wait(); return value; };
            _engine = new LiteEngine(_settings);
            IEnumerable<BsonDocument> Lazy()
            {
                yield return Row(1);
                Wait();
                yield return Row(2);
            }
            var running = Start(() => Record.Exception(() =>
            {
                if (call == "write") _engine.Insert("cut", Lazy(), BsonAutoId.Int32);
                else seen.AddRange(this.Texts(_engine));
            }));
            inside.Wait(Bound).Should().BeTrue();

            // Both also replace pages that the running call may still read.
            for (var i = 1; i <= commits; i++)
            {
                _engine.Insert("saved", new[] { Row(i) }, BsonAutoId.Int32).Should().Be(1);
                _engine.Update("rows", Enumerable.Range(1, Rows).Select(id => Row(id, "new"))).Should().Be(Rows);
            }
            _engine.Dispose();
            go.Set();
            running.Wait(Bound).Should().BeTrue();

            running.Result.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            seen.Should().NotContain("new", "the query began before the updates");
            _settings.ReadTransform = null;
            using var next = new LiteEngine(_settings);
            Count(next, "saved").Should().Be(commits, "each Insert returned before Dispose was called");
            Count(next, "cut").Should().Be(0);
            this.Texts(next).Distinct().Should().Equal("new");
        }

        [Theory]
        [MemberData(nameof(Databases))]
        public void A_checkpoint_beside_an_open_result_leaves_a_database_that_opens_without_the_engine(string kind, string password)
        {
            this.Create(kind, password);
            _engine = new LiteEngine(_settings);
            var log = 0L;
            using (var reader = _engine.Query("rows", new Query()))
            {
                reader.Read().Should().BeTrue();
                for (var round = 1; round <= 6; round++)
                {
                    _engine.Update("rows", Enumerable.Range(1, Rows).Select(id => Row(id, "round " + round))).Should().Be(Rows);
                    _engine.Checkpoint();
#if DEBUG || TESTING
                    var length = Disk(_engine).GetFileLength(FileOrigin.Log);
                    if (round == 3) log = length;
                    if (round > 3) length.Should().BeLessThan(log * 3 / 2, "the frames that nobody needs any more are used again");
                    if (round > 1) Disk(_engine).Retirement.Root.Should().NotBe(0, "replaced frames that nobody reads are given up");
#endif
                }

                // As a process kill would leave it: the streams as they are, without this engine's memory.
                var copy = new EngineSettings { DataStream = this.Copy(_settings.DataStream), Password = password };
                if (_settings.LogStream != null) copy.LogStream = this.Copy(_settings.LogStream);
                using (var killed = new LiteEngine(copy))
                {
                    this.Texts(killed).Should().Equal(Enumerable.Repeat(copy.LogStream != null ? "round 6" : "old", Rows),
                        "without a log the last checkpoint counts, and the open result kept that one back");
                    killed.Update("rows", new[] { Row(1, "again") }).Should().Be(1);
                }

                var read = 1;
                do
                {
                    if (reader.Current["text"].AsString != "old") break;
                }
                while (reader.Read() && ++read > 0);
                read.Should().Be(Rows, "the result still reads what it began with");
            }

            _engine.Checkpoint();
            _engine.Update("rows", new[] { Row(1, "last") }).Should().Be(1);
            _engine.Dispose();
            using var next = new LiteEngine(_settings);
            this.Texts(next).Should().Equal(new[] { "last" }.Concat(Enumerable.Repeat("round 6", Rows - 1)));
        }

#if DEBUG || TESTING
        [Theory]
        [InlineData("memory", null)]
        [InlineData("file", "secret")]
        public void The_close_waits_for_a_commit_that_is_about_to_write_its_first_frame(string kind, string password)
        {
            this.Create(kind, password);
            _engine = new LiteEngine(_settings);
            using var writing = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            var commit = Start(() => Record.Exception(() =>
            {
                _engine.BeginTrans();
                // Only the header changes, and this runs just before its frame gets a place in the empty log.
                _engine.GetMonitor().GetTransaction(true, false, out _).Pages.Commit += header =>
                {
                    header.Pragmas.Set(Pragmas.USER_VERSION, 42, false);
                    writing.Set();
                    go.Wait(Bound);
                };
                _engine.Commit().Should().BeTrue();
            }));
            writing.Wait(Bound).Should().BeTrue();
            Disk(_engine).GetFileLength(FileOrigin.Log).Should().Be(0);

            using var decided = new ManualResetEventSlim();
            _engine.CheckpointStage = stage => { if (stage == "before-commit-lock") decided.Set(); };
            var closing = Start(() =>
            {
                try { return Record.Exception(_engine.Dispose); }
                finally { decided.Set(); }
            });
            decided.Wait(Bound).Should().BeTrue();
            go.Set();
            commit.Wait(Bound).Should().BeTrue();
            closing.Wait(Bound).Should().BeTrue();

            commit.Result.Should().BeNull();
            closing.Result.Should().BeNull();
            using var next = new LiteEngine(_settings);
            next.Pragma(Pragmas.USER_VERSION).AsInt32.Should().Be(42);
        }

        [Fact]
        public void A_cut_off_query_never_gets_a_page_that_the_close_replaced()
        {
            this.Create("memory", null);
            _engine = new LiteEngine(_settings);
            using var reading = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            var seen = new List<string>();
            var armed = false;
            _engine.BeforePageRead = (position, origin) =>
            {
                // The page is chosen and its stream is open, but it has not been read yet.
                if (origin != FileOrigin.Data || !armed) return;
                armed = false;
                reading.Set();
                go.Wait(Bound);
            };
            var query = Start(() => Record.Exception(() =>
            {
                using var reader = _engine.Query("rows", new Query());
                while (reader.Read())
                {
                    seen.Add(reader.Current["text"].AsString);
                    if (seen.Count == 1) armed = true;
                }
            }));
            reading.Wait(Bound).Should().BeTrue("the query reads more than one page of rows");
            _engine.Update("rows", Enumerable.Range(1, Rows).Select(id => Row(id, "new"))).Should().Be(Rows);
            _engine.Dispose();
            go.Set();
            query.Wait(Bound).Should().BeTrue();

            query.Result.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            seen.Should().NotBeEmpty().And.OnlyContain(text => text == "old");
        }
#endif

        /// <summary>The rows are in the data stream and the log is empty.</summary>
        private void Create(string kind, string password)
        {
            _settings = new EngineSettings { Password = password };
            _settings.DataStream = this.Add(kind == "file"
                ? new FileStream(_file.Filename, System.IO.FileMode.Create, FileAccess.ReadWrite)
                : (Stream)new MemoryStream());
            if (kind == "memory and log") _settings.LogStream = this.Add(new MemoryStream());
            using var seed = new LiteEngine(_settings);
            seed.Insert("rows", Enumerable.Range(1, Rows).Select(id => Row(id, "old")), BsonAutoId.Int32);
        }

        private Stream Add(Stream stream)
        {
            _streams.Add(stream);
            return stream;
        }

        private Stream Copy(Stream stream)
        {
            var copy = this.Add(new MemoryStream());
            var position = stream.Position;
            stream.Position = 0;
            stream.CopyTo(copy);
            stream.Position = position;
            copy.Position = 0;
            return copy;
        }

        private IEnumerable<string> Texts(LiteEngine engine)
        {
            using var reader = engine.Query("rows", new Query());
            while (reader.Read()) yield return reader.Current["text"].AsString;
        }

        private static int Count(LiteEngine engine, string collection)
        {
            using var reader = engine.Query(collection, new Query());
            var count = 0;
            while (reader.Read()) count++;
            return count;
        }

        private static BsonDocument Row(int id, string text = "") =>
            new BsonDocument { ["_id"] = id, ["text"] = text, ["payload"] = new string('x', 500) };

        private static Task<T> Start<T>(Func<T> action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

#if DEBUG || TESTING
        private static DiskService Disk(LiteEngine engine) => (DiskService)typeof(LiteEngine)
            .GetField("_disk", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
#endif
    }
}
