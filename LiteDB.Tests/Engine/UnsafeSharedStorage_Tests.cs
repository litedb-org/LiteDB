using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// D-23 (owner decision 2026-12-21): network, virtual and unknown storage is refused unless the connection
    /// opts in with Admission=unsafe-shared-storage. Under the opt-in the file opens without native admission
    /// but with the process host, reports itself once on the LiteDB.Admission event source, and refuses the
    /// experimental checkpoint modes. Storage that grants a conflicting trial lock counts as not enforcing locks.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class UnsafeSharedStorage_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-unsafe-storage-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        private string Canonical => DatabaseFileIdentity.CanonicalPath(Filename);

        public UnsafeSharedStorage_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private ConnectionString OptIn() => new ConnectionString { Filename = Filename, Admission = AdmissionMode.UnsafeSharedStorage };

        // Before: each LiteDatabase on unqualified storage was an independent engine. On Linux and macOS the
        // second facade did not see the first one's commits (its own WAL index) and both wrote the file; on
        // Windows the second one failed with a sharing violation.
        [Fact]
        public void Facades_on_opted_in_storage_share_one_host_core()
        {
            using (AdmissionTestHooks.UnsupportedVolume(Canonical))
            using (var first = new LiteDatabase(OptIn()))
            using (var second = new LiteDatabase(OptIn()))
            {
                first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                Assert.NotNull(second.GetCollection("docs").FindById(1)); // both facades use one storage core
                second.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                first.GetCollection("docs").Count().Should().Be(2);
                Info(second)["nativeAdmission"].AsString.Should().Be("off");
            }
            using var cold = new LiteDatabase(Filename);
            cold.GetCollection("docs").Count().Should().Be(2);
        }

        [Fact]
        public void The_opt_in_warns_once_per_file_with_class_file_system_and_reason()
        {
            var reports = new List<string>();
            AdmissionDiagnostics.Reports = (file, storageClass, fileSystem, reason) =>
            {
                if (file == Canonical) lock (reports) reports.Add(storageClass + "|" + fileSystem + "|" + reason);
            };
            try
            {
                using (AdmissionTestHooks.UnsupportedVolume(Canonical, StorageClass.Virtual, "fuse.bindfs"))
                {
                    using (var db = new LiteDatabase(OptIn())) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                    using (var again = new LiteDatabase(OptIn())) again.GetCollection("docs").Count().Should().Be(1);
                }
            }
            finally { AdmissionDiagnostics.Reports = null; }
            reports.Should().Equal("virtual|fuse.bindfs|virtual");
        }

        [Fact]
        public void Experimental_checkpoint_modes_are_refused_under_the_opt_in()
        {
            var mode2 = OptIn();
            mode2.CheckpointSyncs = 2;
            mode2.CheckpointSyncsExperimental = true;
            using (AdmissionTestHooks.UnsupportedVolume(Canonical))
            {
                Action open = () => { using var db = new LiteDatabase(mode2); db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 }); };
                open.Should().Throw<Exception>().Where(e => Flatten(e).Any(inner =>
                    inner is NotSupportedException && inner.Message.Contains("Admission=unsafe-shared-storage")));
            }
            // On native storage the opt-in is not in effect, and mode 2 keeps working.
            using var native = new LiteDatabase(mode2);
            native.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            Info(native)["nativeAdmission"].AsString.Should().Be("on");
        }

        [Fact]
        public void The_admission_mode_is_part_of_host_compatibility()
        {
            using var first = new LiteDatabase(Filename);
            first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            Action mismatch = () => { using var second = new LiteDatabase(OptIn()); };
            mismatch.Should().Throw<InvalidOperationException>().WithMessage("*Incompatible Direct engine settings*");
            var native = new EngineSettings { Filename = Filename }.LingerFingerprint();
            var optIn = new EngineSettings { Filename = Filename, Admission = AdmissionMode.UnsafeSharedStorage }.LingerFingerprint();
            native.Should().NotBe(optIn);
        }

        // Before: the enforcement probe asked F_OFD_GETLK only, which a lock-forwarding FUSE mount answers with a
        // conflict while it still grants the lock to the second descriptor.
        [Fact]
        public void Storage_that_grants_a_conflicting_trial_lock_is_refused_unless_opted_in()
        {
            using (var seed = new LiteDatabase(Filename)) seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            using (AdmissionTestHooks.IgnoredLocks(Canonical))
            {
                Action open = () => { using var db = new LiteDatabase(Filename); };
                open.Should().Throw<IOException>().Which.Message.Should().Contain("does not enforce byte-range locks")
                    .And.Contain("Admission=unsafe-shared-storage").And.NotContain("another process");
                using var db = new LiteDatabase(OptIn());
                db.GetCollection("docs").Count().Should().Be(1);
                Info(db)["nativeAdmissionOff"].AsString.Should().StartWith("unsafe-shared-storage: local storage").And.EndWith("ignored-locks");
            }
            using var good = new LiteDatabase(Filename);
            Info(good)["nativeAdmission"].AsString.Should().Be("on");
        }

        [Fact]
        public void A_platform_without_the_native_lock_abi_shares_one_host_and_warns()
        {
            var full = Path.GetFullPath(Filename);
            var reports = new List<string>();
            AdmissionDiagnostics.Reports = (file, storageClass, fileSystem, reason) =>
            {
                if (file == full) lock (reports) reports.Add(storageClass + "|" + reason);
            };
            try
            {
                using (AdmissionTestHooks.UnsupportedPlatform(full))
                using (var first = new LiteDatabase(Filename))
                using (var second = new LiteDatabase(Filename))
                {
                    first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                    Assert.NotNull(second.GetCollection("docs").FindById(1)); // both facades use one storage core
                    Info(first)["nativeAdmissionOff"].AsString.Should().StartWith("unsupported platform");
                }
            }
            finally { AdmissionDiagnostics.Reports = null; }
            reports.Should().Equal("local|platform");
        }

#if NET8_0_OR_GREATER
        // D-26: the coordinated engine holds no native admission; its mutex and pipe do not reach other hosts either.
        [Fact]
        public void The_coordinated_engine_is_refused_on_network_storage_unless_opted_in()
        {
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
            using (AdmissionTestHooks.UnsupportedVolume(Canonical))
            {
                Action refused = () => { using var engine = new CoordinatedEngine(Filename); };
                refused.Should().Throw<IOException>().WithMessage("*network storage (nfs4)*Admission=unsafe-shared-storage*");
                File.Exists(Filename).Should().BeFalse("a refused create must not leave an empty database file");
                using var optIn = new CoordinatedEngine(new EngineSettings { Filename = Filename, Admission = AdmissionMode.UnsafeSharedStorage });
                optIn.Insert("docs", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            }
#pragma warning restore LITEDB_EXPERIMENTAL_COORDINATOR
        }
#endif

        [Fact]
        public void Connection_string_parses_and_renders_the_admission_mode()
        {
            new ConnectionString("Filename=a.db;Admission=unsafe-shared-storage").Admission.Should().Be(AdmissionMode.UnsafeSharedStorage);
            new ConnectionString("admission=Native;filename=a.db").Admission.Should().Be(AdmissionMode.Native);
            new ConnectionString("Filename=a.db").Admission.Should().Be(AdmissionMode.Native);
            var rendered = new ConnectionString("Filename=a.db;Admission=unsafe-shared-storage").ToString();
            rendered.Should().Contain("Admission=unsafe-shared-storage");
            new ConnectionString(rendered).Admission.Should().Be(AdmissionMode.UnsafeSharedStorage);
            new ConnectionString("Filename=a.db").ToString().Should().NotContain("Admission");
            Action invalid = () => new ConnectionString("Filename=a.db;Admission=auto");
            invalid.Should().Throw<ArgumentException>().WithMessage("*native or unsafe-shared-storage*");
        }

        private static IEnumerable<Exception> Flatten(Exception error)
        {
            for (var current = error; current != null; current = current.InnerException) yield return current;
        }

        private static BsonDocument Info(LiteDatabase db) => db.GetCollection("$database").FindAll().Single();
    }
}
