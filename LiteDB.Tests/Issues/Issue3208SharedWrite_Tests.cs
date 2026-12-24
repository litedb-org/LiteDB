#if DEBUG || TESTING
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A write that waited for another thread's transaction owns the mutex, and in one-file mode the write turn of
    /// this process, before it is admitted. A Dispose in between must neither break its error nor its clean-up:
    /// what it does not give back blocks every other connection.
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public class Issue3208SharedWrite_Tests : IDisposable
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
        private readonly TempFile _file = new TempFile();

        public void Dispose() => _file.Dispose();

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
#if NET8_0_OR_GREATER
        [InlineData(true, false)]
        [InlineData(true, true)]
#endif
        public void A_write_that_meets_a_dispose_before_its_admission_gives_everything_back(bool oneFile, bool peer)
        {
            var other = this.Open(oneFile);
            if (peer) other.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            else other.Dispose();

            var connection = this.Open(oneFile);
            using var before = new ManualResetEventSlim();
            using var disposed = new ManualResetEventSlim();
            using var checkedAll = new ManualResetEventSlim();
            Exception refused = null;
            connection.BeginTrans().Should().BeTrue();
            var writer = OnAnotherThread(() =>
            {
                refused = Record.Exception(() => connection.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32));
                // An ending thread would give the mutex back by itself.
                checkedAll.Wait(Bound);
            });
            try
            {
                SpinWait.SpinUntil(() => Waiters(connection) > 0, Bound).Should().BeTrue("the write waits for the transaction");
                connection.OwnershipStage = stage =>
                {
                    if (stage != "before-admission") return;
                    before.Set();
                    disposed.Wait(Bound);
                };
                connection.Commit();
                before.Wait(Bound).Should().BeTrue();

                var closing = OnAnotherThread(connection.Dispose);
                // It may wait for the write, or not.
                closing.Wait(TimeSpan.FromMilliseconds(500));
                disposed.Set();
                closing.Wait(Bound).Should().BeTrue();

                var next = OnAnotherThread(() =>
                {
                    using var last = peer ? other : this.Open(oneFile);
                    last.Insert("rows", new[] { Row(3) }, BsonAutoId.Int32).Should().Be(1);
                });
                next.Wait(Bound).Should().BeTrue("the write gave back the mutex and the write turn");
                SpinWait.SpinUntil(() => refused != null, Bound).Should().BeTrue();
                refused.Should().BeOfType<ObjectDisposedException>();
            }
            finally
            {
                disposed.Set();
                checkedAll.Set();
            }
            writer.Wait(Bound).Should().BeTrue();
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// The write starts while another thread's transaction holds the write turn. That transaction ends and
        /// another connection takes the turn before the write has got the mutex.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_write_takes_the_write_turn_only_with_the_mutex(bool dispose)
        {
            var connection = this.Open(oneFile: true);
            var others = new[] { this.Open(oneFile: true), this.Open(oneFile: true) };
            foreach (var other in others) other.Insert("rows", new[] { Row() }, BsonAutoId.Int32);
            using var atTurn = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            connection.BeginTrans().Should().BeTrue();
            connection.Insert("rows", new[] { Row() }, BsonAutoId.Int32);
            var transaction = Thread.CurrentThread;
            connection.OwnershipStage = stage =>
            {
                if (stage != "write-turn" || Thread.CurrentThread == transaction) return;
                atTurn.Set();
                goOn.Wait(Bound);
            };
            Exception error = null;
            var writer = OnAnotherThread(() => error = Record.Exception(() => connection.Insert("rows", new[] { Row() }, BsonAutoId.Int32)));
            try
            {
                SpinWait.SpinUntil(() => atTurn.IsSet || Waiters(connection) > 0, Bound).Should().BeTrue();
                atTurn.IsSet.Should().BeFalse("the transaction has the mutex");
                if (dispose) OnAnotherThread(connection.Dispose).Wait(Bound).Should().BeTrue();
                else connection.Commit();
            }
            finally
            {
                goOn.Set();
            }

            foreach (var other in others)
                OnAnotherThread(() => other.Insert("rows", new[] { Row() }, BsonAutoId.Int32)).Wait(Bound).Should().BeTrue("nobody keeps the turn");
            writer.Wait(Bound).Should().BeTrue();
            if (dispose) error.Should().BeOfType<ObjectDisposedException>();
            else error.Should().BeNull();
            connection.Dispose();
            foreach (var other in others) other.Dispose();
        }
#endif

        private SharedEngine Open(bool oneFile) =>
            new SharedEngine(new EngineSettings { Filename = _file.Filename, SharedOneFile = oneFile });

        private static int Waiters(SharedEngine connection) => (int)typeof(SharedEngine)
            .GetField("_mutexWaiters", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(connection);

        private static BsonDocument Row() => new BsonDocument();

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id };

        private static Task OnAnotherThread(Action action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
}
#endif
