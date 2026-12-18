#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// B1-14-1: processes in different mount namespaces (containers, bind mounts) can share the data
    /// file and WAL while each reaches its own <c>-shm</c>. Each would build a valid authority, and a
    /// checkpoint on one side could reclaim WAL pages a reader on the other side still needs. The
    /// coordination file is now bound to the data inode, so the second authority is refused before it
    /// touches its map or storage. A child process redirects its <c>-shm</c> (the
    /// <see cref="SharedMemoryAuthority.CoordinationPath"/> seam), as a per-namespace bind mount would.
    /// </summary>
    public sealed class WindowsOnlyFactAttribute : FactAttribute
    {
        public WindowsOnlyFactAttribute()
        {
            if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                Skip = "Windows LockFileEx probe behaviour; Unix probes with F_OFD_GETLK and takes no lock.";
        }
    }

    public class SharedOneFileSplitCoordination_Tests : IDisposable
    {
        private const string OtherSuffix = "-shm-other-namespace";
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-split-shm-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        private string OtherCoordination => this.Filename + OtherSuffix;

        public SharedOneFileSplitCoordination_Tests()
        {
            Directory.CreateDirectory(_directory);
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = this.Filename }));
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
        }

        private SharedEngine OpenAttached()
        {
            var engine = new SharedEngine(new EngineSettings { Filename = this.Filename, SharedOneFile = true, SharedLinger = 0 });
            try
            {
                using (var reader = engine.Query("docs", new Query())) while (reader.Read()) { }
                return engine;
            }
            catch { engine.Dispose(); throw; }
        }

        private static async Task<string> Run(string mode, string filename, string variant)
        {
            using var child = new MvccProcess(mode, filename, null, variant);
            var line = await child.ReadLine(TimeSpan.FromSeconds(30));
            await child.Expect("done");
            await child.Finish();
            return line;
        }

        [OneFileFact]
        public async Task Process_reaching_another_coordination_file_is_refused_while_a_participant_is_live()
        {
            using (var live = this.OpenAttached())
            {
                var split = await Run("split-shm-open", this.Filename, "split");
                split.Should().StartWith("refused: ").And.Contain("coordination split",
                    "a second authority for the same data file would hide each side's readers from the other's checkpoint");
                // Refused before bootstrap allocated or published anything in its own coordination file.
                File.Exists(this.OtherCoordination).Should().BeTrue("the child really reached another coordination file");
                new FileInfo(this.OtherCoordination).Length.Should().Be(0);

                (await Run("split-shm-open", this.Filename, "same")).Should().Be("opened 1",
                    "peers that reach the same coordination file still join (positive control)");
                live.Insert("docs", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
            }

            // Alone, the other coordination file is a valid authority. Now this process is refused.
            using (var holder = new MvccProcess("split-shm-hold", this.Filename, null, "split"))
            {
                (await holder.ReadLine(TimeSpan.FromSeconds(30))).Should().Be("opened 1,2");
                Action open = () => { using var refused = this.OpenAttached(); };
                open.Should().Throw<Exception>().Where(e => Messages(e).Contains("coordination split"));
                holder.Send("continue");
                await holder.Expect("done");
                await holder.Finish();
            }

            // No stale binding survives either side.
            using (var reopened = this.OpenAttached())
                reopened.Query("docs", new Query()).ToEnumerable().Select(d => d["_id"].AsInt32)
                    .Should().BeEquivalentTo(new[] { 1, 2 });
            (await Run("split-shm-open", this.Filename, "split")).Should().Be("opened 1,2");
        }

        [OneFileFact]
        public void Coordination_binding_claims_before_probing_and_is_released_with_its_authority()
        {
            var settings = new EngineSettings { Filename = this.Filename, SharedMode = true, SharedOneFile = true };
            using var foreign = new DatabaseFileLock(this.Filename, readOnly: true, create: false);
            using (var admission = NativeAdmission.Open(settings, true))
            {
                // A participant of another coordination file is live: refuse before any DMS decision.
                DatabaseCoordinationLock.Claim(foreign, "other-namespace-shm");
                Action refused = () => { using var authority = Open(settings, admission); };
                refused.Should().Throw<IOException>().WithMessage("*coordination split*");
                foreign.Unlock(DatabaseCoordinationLock.PointFor("other-namespace-shm"));

                using (var authority = Open(settings, admission))
                {
                    // Every participant of this coordination file shares its byte; any other is refused.
                    var own = DatabaseCoordinationLock.Claim(foreign, authority.Locks.Identity);
                    foreign.Unlock(own);
                    Action other = () => DatabaseCoordinationLock.Claim(foreign, "other-namespace-shm");
                    other.Should().Throw<IOException>().WithMessage("*coordination split*");
                    // A second authority of this process may not bind another coordination file either.
                    Action local = () => NativeAdmission.BindCoordination(admission.Identity, "other-namespace-shm").Dispose();
                    local.Should().Throw<IOException>().WithMessage("*coordination split*");
                    using (var second = Open(settings, admission)) second.Locks.Identity.Should().Be(authority.Locks.Identity);
                    other.Should().Throw<IOException>("the first authority still holds the binding");
                }

                // The admission is still open; the closed authority's binding is not.
                var released = DatabaseCoordinationLock.Claim(foreign, "other-namespace-shm");
                foreign.Unlock(released);
            }
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = this.Filename }));
            db.GetCollection("docs").Count().Should().Be(1);
        }

        [OneFileFact]
        public void Coordination_binding_follows_a_rebuild_to_the_new_data_inode()
        {
            using var engine = new SharedEngine(new EngineSettings { Filename = this.Filename, SharedOneFile = true, SharedLinger = 0 });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
            var table = engine.MappedReaderTable;
            var before = table.Admission.Identity;
            db.Rebuild();
            table.Admission.Identity.Should().NotBe(before, "rebuild installs a new data inode");
            // A process reaching the new inode through another coordination file is still refused.
            using (var foreign = new DatabaseFileLock(this.Filename, readOnly: true, create: false))
            {
                foreign.Identity.Should().Be(table.Admission.Identity);
                Action other = () => DatabaseCoordinationLock.Claim(foreign, "other-namespace-shm");
                other.Should().Throw<IOException>().WithMessage("*coordination split*");
                foreign.Unlock(DatabaseCoordinationLock.Claim(foreign, table.Authority.Locks.Identity));
            }
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 3 });
            db.GetCollection("docs").Query().ToEnumerable().Select(d => d["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2, 3 });
        }

        /// <summary>
        /// A replacement that faults after the entry moved to the new inode but before the binding
        /// was re-claimed there (here: the path claim throws) leaves the new file without the byte.
        /// Closing must not unlock a byte that file never held: Windows UnlockFileEx fails (158).
        /// </summary>
        [OneFileFact]
        public void Faulted_replacement_closes_without_unlocking_a_byte_the_new_file_never_held()
        {
            var engine = new SharedEngine(new EngineSettings { Filename = this.Filename, SharedOneFile = true, SharedLinger = 0 });
            var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
            var entry = engine.MappedReaderTable.Admission.RegistryKey;
            NativeAdmission.ReplacementStage = (path, stage) =>
            {
                if (path == entry.Path && stage == "replacement-published") throw new IOException("injected path claim failure");
            };
            try
            {
                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<Exception>();
            }
            finally { NativeAdmission.ReplacementStage = null; }
            entry.Faulted.Should().BeTrue();
            entry.CoordinationFile.Should().NotBeSameAs(entry.File, "the new file never got the coordination byte");
            Action close = () => { db.Dispose(); engine.Dispose(); };
            close.Should().NotThrow();
            using var cold = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = this.Filename }));
            cold.GetCollection("docs").Query().ToEnumerable().Select(d => d["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2 });
        }

        /// <summary>
        /// Windows has no lock query: <c>Conflicts</c> takes a trial exclusive lock, so a peer probing
        /// the domain at the same moment (different server-container silos are not serialized by the
        /// Global bootstrap mutex) briefly looks like another coordination file. The probe retries a
        /// bounded number of times on that, and still refuses a byte that stays held.
        /// </summary>
        [WindowsOnlyFact]
        public void Windows_probe_waits_out_a_peer_trial_lock_but_refuses_a_held_byte()
        {
            const string identity = "this-coordination-file";
            var point = DatabaseCoordinationLock.PointFor(identity);
            var trial = point == DatabaseCoordinationLock.Start ? point + 1 : DatabaseCoordinationLock.Start;
            using var mine = new DatabaseFileLock(this.Filename, readOnly: true, create: false);
            using var peer = new DatabaseFileLock(this.Filename, readOnly: true, create: false);
            peer.Lock(trial, exclusive: true); // a peer's probe in flight
            var release = Task.Run(async () => { await Task.Delay(30); peer.Unlock(trial); });
            DatabaseCoordinationLock.Claim(mine, identity).Should().Be(point);
            release.Wait();
            mine.Unlock(point);

            peer.Lock(trial, exclusive: false); // a live participant of another coordination file
            Action refused = () => DatabaseCoordinationLock.Claim(mine, identity);
            refused.Should().Throw<IOException>().WithMessage("*coordination split*");
            peer.Unlock(trial);
            mine.Unlock(DatabaseCoordinationLock.Claim(mine, identity));
        }

        // Binding precedes storage validation; this test exercises only the binding.
        private static SharedMemoryAuthority Open(EngineSettings settings, NativeAdmission admission) =>
            SharedMemoryAuthority.Open(settings, admission.Identity, () => { });

        private static string Messages(Exception error)
        {
            var text = "";
            for (var current = error; current != null; current = current.InnerException) text += current.Message + " | ";
            return text;
        }

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
#endif
