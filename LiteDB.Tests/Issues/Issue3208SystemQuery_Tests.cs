using System;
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
    /// A query of a system collection uses its own transaction.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class Issue3208SystemQuery_Tests : IDisposable
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
        private readonly TempFile _file = new TempFile();
        private readonly LiteEngine _survivor;
        private readonly LiteEngine _peer;
        private readonly EngineState _state;

        public Issue3208SystemQuery_Tests()
        {
            _survivor = this.Open();
            for (var i = 0; i < 6; i++)
            {
                _survivor.Insert("c" + i, Enumerable.Range(1, 300).Select(id => Row(id)), BsonAutoId.Int32);
            }
            _survivor.Checkpoint();
            _peer = this.Open();
            _state = (EngineState)typeof(LiteEngine).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_survivor);
        }

        public void Dispose()
        {
            _peer.Dispose();
            _survivor.Dispose();
            _file.Dispose();
        }

        [Theory]
        [InlineData("$dump")]
        [InlineData("$page_list")]
        [InlineData("$indexes")]
        public void A_system_query_does_not_use_the_transaction_of_another_reader(string collection)
        {
            var expected = Count(_survivor, collection);
            // The idle reader is the first transaction of this thread, and the peer's.
            using var idle = _peer.Query("c0", new Query());
            idle.Read().Should().BeTrue();

            using var reader = _survivor.Query(collection, new Query());
            reader.Read().Should().BeTrue();
            reader.Read().Should().BeTrue();
            _peer.Dispose();
            var rows = 2;
            while (reader.Read()) rows++;

            rows.Should().Be(expected);
            this.NobodyElseIsAffected();
        }

        [Theory]
        [InlineData("$dump", false)]
        [InlineData("$dump", true)]
        [InlineData("$page_list", false)]
        [InlineData("$page_list", true)]
        [InlineData("$indexes", false)]
        [InlineData("$indexes", true)]
        public void Disposing_another_reader_during_a_system_query_affects_only_that_reader(string collection, bool ofPeer)
        {
            var expected = Count(_survivor, collection);
            using var idle = _peer.Query("c0", new Query());
            idle.Read().Should().BeTrue();
            var thread = Thread.CurrentThread;
            var reads = 0;
            _state.BeforePageRead = (_, __) =>
            {
                if (Thread.CurrentThread != thread || ++reads != 2) return;
                _state.BeforePageRead = null;
                OnAnotherThread(_peer.Dispose);
            };

            var rows = 0;
            Action query = () => rows = Count(ofPeer ? _peer : _survivor, collection);

            if (ofPeer) query.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            else
            {
                query.Should().NotThrow();
                rows.Should().Be(expected);
            }
            reads.Should().Be(2, "the peer was disposed while the query read");
            this.NobodyElseIsAffected();
        }

        private void NobodyElseIsAffected()
        {
            _state.Stopped.Should().BeFalse();
            Count(_survivor, "c1").Should().BeGreaterOrEqualTo(300);
            _survivor.Dispose();
            _peer.Dispose();
            File.ReadAllBytes(_file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0, "the file is not damaged");
        }

        private static int Count(LiteEngine engine, string collection)
        {
            using var reader = engine.Query(collection, new Query());
            var rows = 0;
            while (reader.Read()) rows++;
            return rows;
        }

        private static void OnAnotherThread(Action action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                .Wait(Bound).Should().BeTrue("nothing here may wait for the call that is paused");

        private LiteEngine Open() => new LiteEngine(new EngineSettings { Filename = _file.Filename });

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["payload"] = new string('x', 200) };
    }
}
