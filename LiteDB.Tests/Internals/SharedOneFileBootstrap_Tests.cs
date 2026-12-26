#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;
using LiteDB.Tests;

namespace LiteDB.Internals
{
    public class SharedOneFileBootstrap_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-shm-bootstrap-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        public SharedOneFileBootstrap_Tests()
        {
            Directory.CreateDirectory(_directory);
            using var db = new LiteDatabase(Filename);
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "acknowledged" });
            db.GetCollection("docs").EnsureIndex("value");
            db.GetCollection("unrelated").Insert(new BsonDocument { ["_id"] = 7, ["payload"] = new string('z', 20000) });
        }
        [OneFileFact]
        public void Closing_ephemeral_view_keeps_peer_coherent_and_reopens_without_a_flush_contract()
        {
            var path = Path.Combine(_directory, "view.shm");
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            file.SetLength(8192);
            using var peer = new SharedMemoryMap(file, file.Length);
            var closing = new SharedMemoryMap(file, file.Length);
            closing.Store(0, 123);
            closing.Dispose();
            closing.Dispose();
            peer.Load(0).Should().Be(123);
            peer.Store(8, 456);
            using var reopened = new SharedMemoryMap(file, file.Length);
            reopened.Load(8).Should().Be(456);
            reopened.Store(16, 789);
            peer.Load(16).Should().Be(789);
        }

        internal static readonly string[] Cuts = { "bootstrap-wait", "created", "invalidated", "allocated", "mapped", "odd", "envelope-a", "envelope-b",
            "before-storage", "after-storage", "before-ready", "ready", "before-dms-downgrade", "downgraded", "write-released", "claimed", "before-close", "closed" };
        public static IEnumerable<object[]> Boundaries => Cuts.Select(s => new object[] { s });
        private EngineSettings Settings(int processes = 256, int generations = 256) => new EngineSettings
        { Filename = Filename, SharedMode = true, SharedProcessCapacity = processes, SharedGenerationCapacity = generations };
        private SharedMemoryAuthority Open(EngineSettings settings, NativeAdmission admission, Action validate = null) =>
            SharedMemoryAuthority.Open(settings, admission.Identity, validate ?? (() => Validate(settings, admission)));
        internal static void Validate(EngineSettings settings, NativeAdmission admission)
        {
            using var mutex = SharedMutexFactory.Create(SharedMutexNameFactory.Create(settings.Filename, settings.SharedMutexNameStrategy));
            try { mutex.WaitOne(); } catch (AbandonedMutexException) { }
            try
            {
                var coreSettings = settings.Clone();
                coreSettings.SharedAdmission = admission;
                using var core = new LiteEngine(coreSettings);
                using var db = new LiteDatabase(core, disposeOnClose: false);
                db.GetCollection("docs").FindById(1)["value"].AsString.Should().Be("acknowledged");
                db.GetCollection("docs").FindOne(Query.EQ("value", "acknowledged"))["_id"].AsInt32.Should().Be(1);
                db.GetCollection("unrelated").FindById(7)["payload"].AsString.Should().Be(new string('z', 20000));
            }
            finally { mutex.ReleaseMutex(); }
        }

        [OneFileTheory]
        [MemberData(nameof(Boundaries))]
        public void Every_bootstrap_exception_boundary_releases_and_reinitializes_twice(string cut)
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            for (var repeat = 0; repeat < 2; repeat++)
            {
                var hit = false;
                SharedMemoryAuthority.BootstrapStage = stage => { if (stage == cut) { hit = true; throw new IOException("injected " + cut); } };
                try
                {
                    Action fail = () => { using var authority = Open(settings, admission); };
                    fail.Should().Throw<IOException>().WithMessage("injected " + cut);
                    hit.Should().BeTrue();
                }
                finally { SharedMemoryAuthority.BootstrapStage = null; }
            }
            using var recovered = Open(settings, admission);
            recovered.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
            Directory.GetFiles(_directory).Select(Path.GetFileName).Should().BeEquivalentTo(new[] { "test.db", "test.db-shm" });
        }

        [OneFileTheory]
        [MemberData(nameof(Boundaries))]
        public async Task Every_bootstrap_process_death_boundary_recovers_after_repeated_death(string cut)
        {
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var child = new MvccProcess("one-file-bootstrap-cut", Filename, null, cut);
                await child.Expect("ready");
                await child.Kill();
            }
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            using var recovered = Open(settings, admission);
            recovered.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
        }

        [OneFileFact]
        public void Wake_name_follows_envelope_publication_and_quiescent_replacement_retires_the_old_name()
        {
            var settings = Settings(2, 3);
            using var admission = NativeAdmission.Open(settings, true);
            var identities = new HashSet<Guid>();
            SharedMemoryAuthority.BootstrapStage = stage =>
            {
                if (stage != "envelope-b" && stage != "before-storage") return;
                var bytes = MappedPlatformTestNative.ReadAllBytes(SharedMemoryAuthority.PathFor(Filename));
                var first = SharedMemoryEnvelope.Decode(bytes.Take(SharedMemoryLayout.EnvelopeBytes).ToArray(),
                    Filename, admission.Identity);
                var second = SharedMemoryEnvelope.Decode(bytes.Skip(SharedMemoryLayout.Page)
                    .Take(SharedMemoryLayout.EnvelopeBytes).ToArray(), Filename, admission.Identity);
                second.Authority.Should().Be(first.Authority);
                identities.Add(first.Authority);
                SharedPlatformWake_Tests.AssertDarwinNameExists(first.Authority, stage == "before-storage");
            };
            try
            {
                Guid old;
                using (var first = Open(settings, admission)) old = first.Header.Authority;
                // Raw authority disposal closes handles but retains the published
                // namespace for recovery; a quiescent capacity reset must retire it.
                SharedPlatformWake_Tests.AssertDarwinNameExists(old, true);
                using (var replacement = Open(Settings(3, 5), admission))
                {
                    replacement.Header.Authority.Should().NotBe(old);
                    SharedPlatformWake_Tests.AssertDarwinNameExists(old, false);
                }
                identities.Count.Should().Be(2);
                for (var repeat = 0; repeat < 2; repeat++) Validate(settings, admission);
            }
            finally
            {
                SharedMemoryAuthority.BootstrapStage = null;
                foreach (var identity in identities) SharedWakeSignal.Retire(identity);
            }
        }

        [OneFileFact]
        public void First_opener_chooses_capacity_later_openers_map_declared_size_and_only_quiescence_changes_it()
        {
            var settings = Settings(2, 3);
            settings.SharedMemorySize = 65536;
            using var admission = NativeAdmission.Open(settings, true);
            Guid old;
            using (var first = Open(settings, admission))
            {
                old = first.Header.Authority;
                using var second = Open(Settings(8, 1024), admission);
                second.Header.Authority.Should().Be(old);
                second.Header.Processes.Should().Be(2);
                second.Header.Generations.Should().Be(3);
                second.Map.Size.Should().Be(65536);
                new FileInfo(SharedMemoryAuthority.PathFor(Filename)).Length.Should().Be(65536);
                Action full = () => { using var third = Open(settings, admission); };
                full.Should().Throw<IOException>().WithMessage("*capacity*");
            }
            using var resized = Open(Settings(3, 512), admission);
            resized.Header.Authority.Should().NotBe(old);
            resized.Header.Processes.Should().Be(3);
            resized.Header.Generations.Should().Be(512);
        }

        [OneFileTheory]
        [InlineData(8)] [InlineData(48)] [InlineData(80)] [InlineData(112)] [InlineData(224)]
        public void Unknown_abi_capabilities_identity_and_damaged_live_headers_refuse_without_mutation(int offset)
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            using var live = Open(settings, admission);
            var original = live.Map.Read(0, 256);
            var changed = (byte[])original.Clone();
            changed[offset] ^= 4;
            live.Map.Write(0, changed);
            var before = MappedPlatformTestNative.ReadAllBytes(Filename);
            Action attach = () => { using var other = Open(settings, admission); };
            attach.Should().Throw<IOException>();
            MappedPlatformTestNative.ReadAllBytes(Filename).Should().Equal(before);
            live.Map.Read(0, 256).Should().Equal(changed);
            live.Map.Write(0, original);
            using var valid = Open(settings, admission);
            valid.Header.Authority.Should().Be(live.Header.Authority);
        }

        [OneFileFact]
        public void Copied_coordination_file_is_reset_and_never_authorizes_another_database()
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            using var original = Open(settings, admission);
            var saved = MappedPlatformTestNative.ReadAllBytes(Filename + "-shm");
            var other = Path.Combine(_directory, "other.db");
            File.Copy(Filename, other);
            File.WriteAllBytes(other + "-shm", saved);
            var copied = new EngineSettings { Filename = other, SharedMode = true };
            using var otherAdmission = NativeAdmission.Open(copied, true);
            var calls = 0;
            var retired = new List<Guid>();
            SharedWakeSignal.Retired = authority => { lock (retired) retired.Add(authority); };
            try
            {
                using var authority = SharedMemoryAuthority.Open(copied, otherAdmission.Identity,
                    () => { calls++; Validate(copied, otherAdmission); });
                authority.Header.Authority.Should().NotBe(original.Header.Authority, "a shared authority is a shared wake name");
                authority.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
            }
            finally { SharedWakeSignal.Retired = null; }
            calls.Should().Be(1, "the copied map proves nothing about the copied data file");
            lock (retired) retired.Should().NotContain(original.Header.Authority, "the original is open and uses its wake name");
            SharedPlatformWake_Tests.AssertDarwinNameExists(original.Header.Authority, true);
            using var attached = Open(settings, admission);
            attached.Header.Authority.Should().Be(original.Header.Authority);
        }

        [OneFileFact]
        public void Interrupted_native_allocation_retries_without_changing_database_bytes()
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            var before = MappedPlatformTestNative.ReadAllBytes(Filename);
            if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                System.Runtime.InteropServices.OSPlatform.OSX))
            {
                for (var repeat = 0; repeat < 2; repeat++)
                {
                    SharedPlatformAllocation.DarwinTruncated = () => throw new IOException("truncated authority");
                    try
                    {
                        Action open = () => { using var authority = Open(settings, admission); };
                        open.Should().Throw<IOException>().WithMessage("truncated authority");
                        new FileInfo(Filename + "-shm").Length.Should().Be(0);
                    }
                    finally { SharedPlatformAllocation.DarwinTruncated = null; }
                }
            }
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var authority = Open(settings, admission);
                authority.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
                Validate(settings, admission);
            }
            MappedPlatformTestNative.ReadAllBytes(Filename).Should().Equal(before);
        }

        /// <summary>
        /// The file had its full length but no blocks after a failed allocation. The next open wrote through a map
        /// of it, and on a full disk the system ends the process for that.
        /// </summary>
        [OneFileFact]
        public void A_full_disk_leaves_no_file_without_blocks_and_says_what_to_do()
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            var full = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows) ? 112 : 28;
            // What a process leaves that is killed between the two steps.
            File.WriteAllBytes(Filename + "-shm", new byte[0]);
            using (var sparse = new FileStream(Filename + "-shm", FileMode.Open)) sparse.SetLength(1 << 20);
            for (var repeat = 0; repeat < 2; repeat++)
            {
                SharedMemoryAuthority.AllocateFile = (file, size) => full;
                try
                {
                    Action open = () => { using var authority = Open(settings, admission); };
                    open.Should().Throw<IOException>().WithMessage("*disk is full*Connection=Direct*");
                }
                finally { SharedMemoryAuthority.AllocateFile = null; }
                new FileInfo(Filename + "-shm").Length.Should().Be(0);
            }
            using (var authority = Open(settings, admission)) authority.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
            Validate(settings, admission);
        }

        [OneFileFact]
        public void Allocation_and_mapping_failures_preserve_storage_and_release_bootstrap()
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            var before = MappedPlatformTestNative.ReadAllBytes(Filename);
            for (var repeat = 0; repeat < 2; repeat++)
            {
                SharedMemoryAuthority.AllocateFile = (file, size) => 28; // modeled ENOSPC
                try
                {
                    Action full = () => { using var authority = Open(settings, admission); };
                    full.Should().Throw<IOException>().WithMessage("*allocation failed*");
                }
                finally { SharedMemoryAuthority.AllocateFile = null; }
                SharedMemoryAuthority.MapFile = (file, size) => throw new IOException("mapping failed");
                try
                {
                    Action map = () => { using var authority = Open(settings, admission); };
                    map.Should().Throw<IOException>().WithMessage("mapping failed");
                }
                finally { SharedMemoryAuthority.MapFile = null; }
            }
            MappedPlatformTestNative.ReadAllBytes(Filename).Should().Equal(before);
            using var recovered = Open(settings, admission);
        }

        [OneFileFact]
        public void Torn_ephemeral_checksums_reset_only_without_surviving_participants()
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            using (var authority = Open(settings, admission))
            {
                foreach (var offset in new[] { 0, SharedMemoryLayout.Page })
                {
                    var bytes = authority.Map.Read(offset, 256);
                    Array.Clear(bytes, 224, 32); // torn trailing checksum stores
                    authority.Map.Write(offset, bytes);
                }
                Action attach = () => { using var other = Open(settings, admission); };
                attach.Should().Throw<IOException>().WithMessage("*checksum*");
            }
            for (var repeat = 0; repeat < 2; repeat++) { using var reset = Open(settings, admission); }
        }

        [OneFileFact]
        public void Successful_bootstrap_visits_all_registered_boundaries_and_invalid_settings_execute_nothing()
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            var hits = new List<string>();
            SharedMemoryAuthority.BootstrapStage = hits.Add;
            try { using var authority = Open(settings, admission); }
            finally { SharedMemoryAuthority.BootstrapStage = null; }
            hits.Should().Equal(Cuts);
            settings.SharedMemorySize = 4096;
            var executed = false;
            Action invalid = () => { using var authority = Open(settings, admission, () => executed = true); };
            invalid.Should().Throw<ArgumentOutOfRangeException>();
            executed.Should().BeFalse();
            using var again = Open(Settings(), admission);
        }

        [OneFileFact]
        public void Empty_zero_partial_and_wrong_length_leftovers_reset()
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            File.WriteAllBytes(Filename + "-shm", new byte[7]);
            using (var recovered = Open(settings, admission)) recovered.Header.Size.Should().Be(1064960);
            foreach (var length in new long[] { 100, 4100, 8192, 16384, SharedMemoryEnvelope.MaximumSize + 4096L })
            {
                using (var raw = new FileStream(Filename + "-shm", FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    raw.SetLength(length);
                var calls = 0;
                using var reset = Open(settings, admission, () => { calls++; Validate(settings, admission); });
                calls.Should().Be(1);
                reset.Header.Size.Should().Be(1064960);
                new FileInfo(Filename + "-shm").Length.Should().Be(1064960);
            }
        }

        [OneFileFact]
        public void Live_authority_refuses_a_different_main_mutex_namespace_before_storage_validation()
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            using var first = Open(settings, admission);
            var changed = Settings();
            changed.SharedMutexNameStrategy = SharedMutexNameStrategy.Sha1Hash;
            var executed = false;
            Action attach = () => { using var other = Open(changed, admission, () => executed = true); };
            attach.Should().Throw<IOException>().WithMessage("*namespace mismatch*same path*strategy*");
            executed.Should().BeFalse();
        }

        [OneFileFact]
        public void Connection_string_round_trips_configurable_size_and_capacity()
        {
            var connection = new ConnectionString("filename=a.db;connection=shared;shared one file=true;shared memory size=2MB;shared process capacity=8;shared generation capacity=512");
            var copy = new ConnectionString(connection.ToStringWithPassword());
            copy.SharedOneFile.Should().BeTrue();
            copy.SharedMemorySize.Should().Be(2 * 1024 * 1024);
            copy.SharedProcessCapacity.Should().Be(8);
            copy.SharedGenerationCapacity.Should().Be(512);
            var defaults = SharedMemoryEnvelope.Create(Settings(), "identity");
            defaults.Size.Should().Be(1064960);
        }
        public void Dispose() { SharedMemoryAuthority.BootstrapStage = null; WindowsFileRelease.DeleteDirectory(_directory); }
    }
}
#endif
