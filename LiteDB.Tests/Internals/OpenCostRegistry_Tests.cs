#if NET8_0_OR_GREATER
using System;
using System.IO;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// open-cheap: an open's release of this process's idle Shared participant skips its canonical
    /// lookup only while no participant is registered. Any registered participant restores the
    /// lookup, and an idle participant of the opened file is still released before Direct admission.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class OpenCostRegistry_Tests : IDisposable
    {
        private readonly string _root = Path.Combine(SharedMappedDirectory.Root, "litedb-open-cost-" + Guid.NewGuid().ToString("N"));

        public OpenCostRegistry_Tests()
        {
            Directory.CreateDirectory(_root);
            LiteDatabase.ReleaseAllIdle();
        }

        public void Dispose()
        {
            LiteDatabase.ReleaseAllIdle();
            WindowsFileRelease.DeleteDirectory(_root);
        }

        // Canonicalization of this name throws on every platform: its parent does not exist.
        private string Unresolvable => Path.Combine(_root, "missing", "data.db");

        private static ConnectionString Parked(string filename) =>
            new ConnectionString { Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = 60_000 };

        [Fact]
        public void An_empty_registry_releases_nothing_without_a_canonical_lookup()
        {
            SharedParticipantRegistry.IsEmpty.Should().BeTrue("no Shared participant is open in this test collection");
            // Control: the lookup itself refuses this name.
            Action lookup = () => SharedParticipantRegistry.ReleaseIdle(Unresolvable, waitForClose: false);
            lookup.Should().Throw<DirectoryNotFoundException>();

            SharedParticipantRegistry.ReleaseIdleForOpen(Unresolvable, waitForClose: false).Should().BeFalse();
            SharedParticipantRegistry.ReleaseIdleForOpen(Unresolvable, waitForClose: false, waitForIdleClose: false).Should().BeFalse();

            // A Direct open and a legacy Shared open of a new file still work and still normalize.
            var direct = Path.Combine(_root, "direct.db");
            using (var db = new LiteDatabase(direct)) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            var legacy = new ConnectionString { Filename = Path.Combine(_root, "legacy.db"), Connection = ConnectionType.Shared, SharedOneFile = false };
            using (var db = new LiteDatabase(legacy)) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            using (var db = new LiteDatabase(direct)) db.GetCollection("rows").Count().Should().Be(1);
            SharedParticipantRegistry.IsEmpty.Should().BeTrue();
        }

        [OneFileFact]
        public void A_registered_participant_restores_the_lookup_and_its_idle_owner_is_released()
        {
            var filename = Path.Combine(_root, "data.db");
            var other = Path.Combine(_root, "other.db");
            using (var db = new LiteDatabase(Parked(other))) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            SharedParticipantRegistry.IsEmpty.Should().BeFalse("the other database's participant lingers");

            // Any registered participant: the open performs the same lookup as before.
            Action lookup = () => SharedParticipantRegistry.ReleaseIdleForOpen(Unresolvable, waitForClose: false);
            lookup.Should().Throw<DirectoryNotFoundException>();

            // An idle participant of the opened file is released before Direct admission.
            using (var db = new LiteDatabase(Parked(filename))) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
            using (var db = new LiteDatabase(filename)) (db.GetCollection("rows").FindById(2) != null).Should().BeTrue();
            // The other database's participant is untouched until released.
            SharedParticipantRegistry.IsEmpty.Should().BeFalse();
            LiteDatabase.ReleaseAllIdle();
            SharedParticipantRegistry.IsEmpty.Should().BeTrue();
        }
    }
}
#endif
