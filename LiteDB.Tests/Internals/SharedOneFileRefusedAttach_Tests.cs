#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// B1-1-01, B1-10-01: another process's writable attach that the engine refuses before storage
    /// recovery (wrong password, collation, invalid settings) must not leave a healthy authority
    /// recovery-fenced. Otherwise the live writer's last Dispose skips its final checkpoint and the
    /// closed .db alone lacks its acknowledged commit. A fence that was already uncertain stays so.
    /// </summary>
    public class SharedOneFileRefusedAttach_Tests : IDisposable
    {
        private const string Password = "secret";
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-refused-attach-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public SharedOneFileRefusedAttach_Tests()
        {
            Directory.CreateDirectory(_directory);
            using var db = new LiteDatabase(new ConnectionString { Filename = Filename, Password = Password });
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = 1 });
            db.GetCollection("docs").EnsureIndex("value");
        }

        private SharedEngine OpenWriter() =>
            new SharedEngine(new EngineSettings { Filename = Filename, SharedOneFile = true, Password = Password });

        private static async Task AttachRefused(string filename, string password, string variant)
        {
            using var child = new MvccProcess("one-file-attach-refused", filename, password, variant);
            var line = await child.ReadLine(TimeSpan.FromSeconds(60));
            line.Should().StartWith("refused ");
            await child.Finish();
        }

        private static void Healthy(SharedMemoryMap map)
        {
            (map.Load(SharedMemoryLayout.Control + 8) & 1).Should().Be(0, "the publication sequence is even");
            map.Load(SharedMemoryLayout.RecoveryOwner).Should().Be(0);
            map.Load(SharedMemoryLayout.WriterOwner).Should().Be(0);
            map.Load(SharedMemoryLayout.FastAdmissionDisabled).Should().Be(0);
        }

        // The closed .db alone, without its WAL: what the last-writable-close contract promises.
        private int ValueInDataFileAlone()
        {
            var copy = Path.Combine(_directory, "copy-" + Guid.NewGuid().ToString("N") + ".db");
            File.Copy(Filename, copy);
            using var db = new LiteDatabase(new ConnectionString { Filename = copy, Password = Password, ReadOnly = true });
            return db.GetCollection("docs").FindOne(Query.GT("value", 0))["value"].AsInt32;
        }

        [OneFileTheory]
        [InlineData("password")]
        [InlineData("collation")]
        [InlineData("cache")]
        [InlineData("page-limit")]
        public async Task Refused_remote_writable_attach_keeps_the_authority_healthy_for_the_last_close(string variant)
        {
            using (var engine = OpenWriter())
            {
                using (var db = new LiteDatabase(engine, disposeOnClose: false))
                    db.GetCollection("docs").Update(new BsonDocument { ["_id"] = 1, ["value"] = 2 }).Should().BeTrue();
                var map = engine.MappedReaderTable.Authority.Map;
                for (var repeat = 0; repeat < 2; repeat++)
                {
                    await AttachRefused(Filename, variant == "password" ? "wrong" : Password, variant);
                    Healthy(map);
                }
                // No further operation here: a writable reopen would repair any fence itself.
            }
            ValueInDataFileAlone().Should().Be(2);
            using (var engine = OpenWriter())
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
                db.GetCollection("docs").FindOne(Query.EQ("value", 2))["_id"].AsInt32.Should().Be(1);
        }

        [OneFileFact]
        public async Task Refused_remote_attach_never_clears_a_fence_that_was_already_uncertain()
        {
            using (var engine = OpenWriter())
            {
                using (var db = new LiteDatabase(engine, disposeOnClose: false))
                    db.GetCollection("docs").Update(new BsonDocument { ["_id"] = 1, ["value"] = 2 }).Should().BeTrue();
                var table = engine.MappedReaderTable;
                table.FenceUncertain();
                await AttachRefused(Filename, "wrong", "password");
                table.Authority.Map.Load(SharedMemoryLayout.RecoveryOwner).Should().NotBe(0);
                table.Authority.Map.Load(SharedMemoryLayout.FastAdmissionDisabled).Should().Be(1);
            }
            // DB+WAL keep the commit; the next writable open recovers it.
            using (var engine = OpenWriter())
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
                db.GetCollection("docs").FindOne(Query.EQ("value", 2))["_id"].AsInt32.Should().Be(1);
            ValueInDataFileAlone().Should().Be(2);
        }

        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);
    }
}
#endif
