using System;
using System.Collections.Generic;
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
    /// The last database of a file closes while a call runs. The files go under that call, so what it runs
    /// into depends on the moment; what it reports may not.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class Issue3208LastClose_Tests : IDisposable
    {
        private const int Rows = 10;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
        private readonly TempFile _file = new TempFile();

        public void Dispose() => _file.Dispose();

        public static IEnumerable<object[]> Commits() =>
            from two in new[] { false, true }
            from password in new[] { null, "secret" }
            from durable in new[] { false, true }
            from call in new[] { "insert", "transaction" }
            select new object[] { two, password, durable, call };

        [Theory]
        [MemberData(nameof(Commits))]
        public void A_saved_commit_is_reported_as_saved(bool two, string password, bool durable, string call)
        {
            // The first Dispose cuts the call off while it commits; the last one takes the files from the
            // checkpoint that follows the commit.
            var engine = this.Open(password, durable);
            engine.Insert("rows", Enumerable.Range(1, Rows).Select(id => Row(id)), BsonAutoId.Int32);
            engine.Pragma(Pragmas.CHECKPOINT, 3);
            engine.Checkpoint();
            var last = two ? this.Open(password, durable) : engine;
            var state = (EngineState)Field(engine, "_state");
            var caller = Thread.CurrentThread;
            var disposals = 0;
            if (two) state.SimulateDiskWriteFail = _ =>
            {
                state.SimulateDiskWriteFail = null;
                disposals++;
                OnAnotherThread(engine.Dispose);
            };
            state.CheckpointStage = stage =>
            {
                if (stage != "before-commit-lock" || Thread.CurrentThread != caller) return;
                state.CheckpointStage = null;
                disposals++;
                OnAnotherThread(last.Dispose);
            };

            Action save = () =>
            {
                if (call == "transaction") engine.BeginTrans().Should().BeTrue();
                engine.Insert("rows", Enumerable.Range(1000, Rows).Select(id => Row(id, 6000)), BsonAutoId.Int32).Should().Be(Rows);
                if (call == "transaction") engine.Commit().Should().BeTrue();
            };
            save.Should().NotThrow();

            disposals.Should().Be(two ? 2 : 1);
            this.Saved(password).Should().Be(2 * Rows);
        }

        private int Saved(string password)
        {
            using var cold = this.Open(password);
            using var reader = cold.Query("rows", new Query());
            var rows = 0;
            while (reader.Read()) rows++;
            return rows;
        }

        private static void OnAnotherThread(Action action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                .Wait(Bound).Should().BeTrue("nothing here may wait for the call that is paused");

        private LiteEngine Open(string password = null, bool durable = true) => new LiteEngine(
            new EngineSettings { Filename = _file.Filename, Password = password, DurableCommits = durable });

        private static BsonDocument Row(int id, int length = 200) =>
            new BsonDocument { ["_id"] = id, ["payload"] = new string('x', length) };

        private static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    }
}
