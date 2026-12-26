#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A ReadTransform callback of an open ForUpdate result makes a nested call on the same connection, and that
    /// call fails with an I/O error that stops the engine. Reading on, or ending the result, must not hang.
    /// </summary>
    public class SharedNestedFailureDeadlock_Tests
    {
        private readonly ITestOutputHelper _output;

        public SharedNestedFailureDeadlock_Tests(ITestOutputHelper output) => _output = output;

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void A_nested_call_that_stops_the_engine_does_not_hang(bool oneFile, bool insert)
        {
            if (oneFile && !SharedMemoryAuthority.IsPlatformQualified) return; // 32-bit Windows
            using var file = new TempFile();
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = file.Filename })))
                db.GetCollection("large").Insert(Enumerable.Range(1, 400).Select(id => Row(id, 5000)));

            SharedEngine engine = null;
            LiteEngine core = null;
            var active = false;
            var calls = 0;
            Exception next = null;
            var settings = new EngineSettings { Filename = file.Filename, SharedOneFile = oneFile };
            settings.ReadTransform = (_, value) =>
            {
                if (!active || calls++ != 0) return value;
                core.SimulateDiskReadFail = core.SimulateDiskWriteFail = _ => throw new IOException("first");
                try
                {
                    if (insert) engine.Insert("large", new[] { Row(1000, 20000) }, BsonAutoId.Int32);
                    else
                    {
                        using var nested = engine.Query("large", new Query { ForUpdate = true });
                        while (nested.Read()) { }
                    }
                }
                catch (Exception error) { _output.WriteLine("nested call: " + error.GetType().Name + ": " + error.Message); }
                // The callback may go on: the next write is refused too, and does not wait for a new tenure.
                next = Record.Exception(() => engine.Insert("large", new[] { Row(1001, 10) }, BsonAutoId.Int32));
                _output.WriteLine("next nested call: " + next?.GetType().Name + ": " + next?.Message);
                return value;
            };
            engine = new SharedEngine(settings);

            // Not disposed after a hang: that would wait for the same thread.
            var reading = new Thread(() =>
            {
                try
                {
                    using var reader = engine.Query("large", new Query { ForUpdate = true });
                    reader.Read();
                    core = (LiteEngine)typeof(SharedEngine).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
                    active = true;
                    while (reader.Read()) { }
                }
                catch (Exception error) { _output.WriteLine("outer result: " + error.GetType().Name + ": " + error.Message); }
            }) { IsBackground = true };
            reading.Start();

            Assert.True(reading.Join(TimeSpan.FromSeconds(20)), "the thread that reads the outer result hangs");
            Assert.True(calls > 0, "the nested call was made");
            Assert.NotNull(next);
            // The connection goes on with a new core.
            Assert.Equal(400, engine.Query("large", new Query()).ToList().Count);
            engine.Dispose();
        }

        private static BsonDocument Row(int id, int length) => new BsonDocument { ["_id"] = id, ["p"] = new string('x', length) };
    }
}
#endif
