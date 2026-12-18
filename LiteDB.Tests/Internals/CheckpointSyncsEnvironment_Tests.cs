using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Sentinel for the CI job that reruns the crash suites in mode 2 (docs/checkpoint-modes.md): with
    /// LITEDB_TEST_CHECKPOINT_SYNCS=2 an engine that chooses no mode must really run two-sync checkpoints,
    /// so a broken hook cannot silently leave that job in mode 4. Without the variable the default is 4.
    /// </summary>
    public class CheckpointSyncsEnvironment_Tests
    {
        [Fact]
        public void Engine_without_a_mode_follows_the_test_environment()
        {
            var forced = Environment.GetEnvironmentVariable("LITEDB_TEST_CHECKPOINT_SYNCS");
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream() }));
            var mode = db.GetCollection("$database").FindAll().Single()["checkpointSyncs"].AsInt32;
            mode.Should().Be(forced == "2" ? 2 : 4, $"LITEDB_TEST_CHECKPOINT_SYNCS={forced ?? "(unset)"}");
        }

        [Fact]
        public void An_explicit_mode_is_never_replaced()
        {
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings
                { DataStream = new MemoryStream(), LogStream = new MemoryStream(), CheckpointSyncs = 4 }));
            db.GetCollection("$database").FindAll().Single()["checkpointSyncs"].AsInt32.Should().Be(4);
        }
    }
}
