using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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

        // Before: only a Direct open was known to the process. A Shared open beside it was accepted in both orders,
        // both wrote the file, and the commits of the one that closed last replaced those of the other.
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public void Direct_and_Shared_refuse_each_other_in_one_process_without_native_admission(bool sharedFirst, bool platform)
        {
            ConnectionString Open(bool shared)
            {
                var connection = platform ? new ConnectionString { Filename = Filename } : OptIn();
                connection.Connection = shared ? ConnectionType.Shared : ConnectionType.Direct;
                return connection;
            }
            using (platform ? AdmissionTestHooks.UnsupportedPlatform(Path.GetFullPath(Filename)) : AdmissionTestHooks.UnsupportedVolume(Canonical))
            {
                using (var first = new LiteDatabase(Open(sharedFirst)))
                {
                    first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                    Action other = () => { using var db = new LiteDatabase(Open(!sharedFirst)); db.GetCollection("docs").Count(); };
                    other.Should().Throw<IOException>().WithMessage("*this process still has the database open in another mode*");
                    using var peer = new LiteDatabase(Open(sharedFirst)); // the same mode still joins
                    peer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                    Info(peer)["nativeAdmission"].AsString.Should().Be("off");
                    first.GetCollection("docs").Count().Should().Be(2);
                }
                using var after = new LiteDatabase(Open(!sharedFirst)); // and the other mode once all are closed
                after.GetCollection("docs").Count().Should().Be(2);
            }
        }

        [Fact]
        public void The_opt_in_warns_once_per_file_with_class_file_system_and_reason()
        {
            var reports = new List<string>();
            AdmissionDiagnostics.Reports = (file, storageClass, fileSystem, reason) =>
            {
                if (file == Canonical) lock (reports) reports.Add(storageClass + "|" + fileSystem + "|" + reason);
            };
            var trace = new WarningListener(Canonical);
            System.Diagnostics.Trace.Listeners.Add(trace);
            try
            {
                using (AdmissionTestHooks.UnsupportedVolume(Canonical, StorageClass.Virtual, "fuse.bindfs"))
                {
                    using (var db = new LiteDatabase(OptIn())) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                    using (var again = new LiteDatabase(OptIn())) again.GetCollection("docs").Count().Should().Be(1);
                }
            }
            finally
            {
                AdmissionDiagnostics.Reports = null;
                System.Diagnostics.Trace.Listeners.Remove(trace);
            }
            reports.Should().Equal("virtual|fuse.bindfs|virtual");
            // Before: EventSource only, which nothing listens to by default (and Native AOT compiles out).
            trace.Warnings.Should().ContainSingle().Which.Should().Contain("without native admission").And.Contain("fuse.bindfs");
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

        // D-28(b), revised: on native storage the opt-in changes nothing, so a facade with it joins the host of a
        // default one. Off native storage a default opener is refused at admission, before it could attach.
        // Before: the requested mode was part of host compatibility and the second facade was refused.
        [Fact]
        public void The_opt_in_joins_a_default_host_on_native_storage()
        {
            using (var first = new LiteDatabase(Filename))
            using (var second = new LiteDatabase(OptIn()))
            {
                first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                Assert.NotNull(second.GetCollection("docs").FindById(1));
                Info(second)["nativeAdmission"].AsString.Should().Be("on");
            }
            new EngineSettings { Filename = Filename }.LingerFingerprint().Should()
                .Be(new EngineSettings { Filename = Filename, Admission = AdmissionMode.UnsafeSharedStorage }.LingerFingerprint());
            using (AdmissionTestHooks.UnsupportedVolume(Canonical))
            using (var optIn = new LiteDatabase(OptIn()))
            {
                optIn.GetCollection("docs").Count().Should().Be(1);
                Action refused = () => { using var db = new LiteDatabase(Filename); };
                refused.Should().Throw<IOException>().WithMessage("*network storage*Admission=unsafe-shared-storage*");
            }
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

        // D-30: fuseblk (ntfs-3g) on a local block device is native storage, and the writer's SETLK trial
        // still refuses it when the daemon ignores locks. Before: every fuseblk mount was refused as virtual.
        [Fact]
        public void Fuseblk_storage_gets_native_admission_behind_the_trial_lock()
        {
            using (var seed = new LiteDatabase(Filename)) seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            using var fuseblk = AdmissionTestHooks.VolumeUnder(DatabaseFileIdentity.CanonicalPath(_directory), StorageClass.Native, "fuseblk");
            using (var db = new LiteDatabase(Filename))
            {
                Info(db)["nativeAdmission"].AsString.Should().Be("on");
                db.GetCollection("docs").Count().Should().Be(1);
            }
            using (AdmissionTestHooks.IgnoredLocks(Canonical))
            {
                Action open = () => { using var db = new LiteDatabase(Filename); };
                open.Should().Throw<IOException>().Which.Message.Should().Contain("does not enforce byte-range locks")
                    .And.Contain("fuseblk").And.Contain("Admission=unsafe-shared-storage");
                using var optIn = new LiteDatabase(OptIn());
                Info(optIn)["nativeAdmissionOff"].AsString.Should().StartWith("unsafe-shared-storage: local storage (fuseblk)")
                    .And.EndWith("ignored-locks");
            }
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
            // Only Linux has a mount table to classify the file by without native calls. Windows and macOS always
            // have the ABI; their row here stands for FreeBSD and other Unixes, where the storage is unknown.
            reports.Should().Equal(RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "local|platform" : "unknown|platform");
        }

        // The hook takes the real ABI-less route (glibc 2.27 on 32-bit ARM): no path fence and no lock file, so
        // no .litedb-admission directory, and one warning for the database, none for the rebuild's temporary copy.
        // Before: the hook still ran the native path fence and the native rebuild-candidate open, and the temporary
        // copy reported itself as a second database.
        [Fact]
        public void A_platform_without_the_native_lock_abi_rebuilds_without_native_files_or_a_second_warning()
        {
            var full = Path.GetFullPath(Filename);
            var reports = new List<string>();
            AdmissionDiagnostics.Reports = (file, storageClass, fileSystem, reason) =>
            {
                if (Path.GetDirectoryName(file) == Path.GetDirectoryName(full)) lock (reports) reports.Add(Path.GetFileName(file));
            };
            try
            {
                using (AdmissionTestHooks.UnsupportedPlatform(full))
                {
                    using (var db = new LiteDatabase(Filename))
                    {
                        db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                        db.Rebuild();
                        db.GetCollection("docs").Count().Should().Be(1);
                    }
                    using var shared = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared });
                    shared.GetCollection("docs").Count().Should().Be(1);
                    Info(shared)["nativeAdmissionOff"].AsString.Should().StartWith("unsupported platform");
                }
            }
            finally { AdmissionDiagnostics.Reports = null; }
            Directory.Exists(Path.Combine(_directory, ".litedb-admission")).Should().BeFalse("no native admission file is made without the ABI");
            reports.Should().Equal(Path.GetFileName(full));
        }

        // D-27 platforms: the mount table still classifies the file. Before: network storage under the opt-in
        // reported only "unsupported platform" and accepted Checkpoint Syncs=2; unclassified storage did too.
        [Fact]
        public void A_platform_without_the_native_lock_abi_reports_the_storage_and_refuses_experimental_modes()
        {
            var full = Path.GetFullPath(Filename);
            var mode2 = OptIn();
            mode2.CheckpointSyncs = 2;
            mode2.CheckpointSyncsExperimental = true;
            using (AdmissionTestHooks.UnsupportedPlatform(full))
            {
                using (AdmissionTestHooks.UnsupportedVolume(Canonical))
                {
                    Action refused = () => { using var db = new LiteDatabase(Filename); };
                    refused.Should().Throw<IOException>().WithMessage("*network storage (nfs4)*Admission=unsafe-shared-storage*");
                    using (var db = new LiteDatabase(OptIn()))
                    {
                        db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                        Info(db)["nativeAdmissionOff"].AsString.Should().StartWith("unsafe-shared-storage: network storage (nfs4), network; unsupported platform");
                    }
                    Action experimental = () => { using var db = new LiteDatabase(mode2); db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 }); };
                    experimental.Should().Throw<Exception>().Where(e => Flatten(e).Any(inner => inner is NotSupportedException));
                }
                using (AdmissionTestHooks.UnsupportedVolume(Canonical, StorageClass.Unknown, "unknown"))
                {
                    using (var db = new LiteDatabase(Filename))
                        Info(db)["nativeAdmissionOff"].AsString.Should().StartWith("unsupported platform").And.EndWith("; storage not classified");
                    var unclassified = new ConnectionString { Filename = Filename, CheckpointSyncs = 2, CheckpointSyncsExperimental = true };
                    Action experimental = () => { using var db = new LiteDatabase(unclassified); db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 3 }); };
                    experimental.Should().Throw<Exception>().Where(e => Flatten(e).Any(inner => inner is NotSupportedException));
                }
            }
        }

#if NET6_0_OR_GREATER
        // Before: the mount table was searched with the unresolved path, so a symlink into a network mount
        // was classified by the link's local mount and opened with only a warning.
        [Fact]
        public void A_platform_without_the_native_lock_abi_classifies_the_real_path_of_a_symlink()
        {
            if (DatabaseFileIdentity.Windows) return; // symlinks need privileges there; the path is resolved alike
            var real = Path.Combine(_directory, "real");
            var link = Path.Combine(_directory, "link");
            Directory.CreateDirectory(real);
            Directory.CreateSymbolicLink(link, real);
            var linked = Path.Combine(link, "test.db");
            using (AdmissionTestHooks.UnsupportedPlatform(Path.GetFullPath(linked)))
            using (AdmissionTestHooks.UnsupportedVolume(Path.Combine(DatabaseFileIdentity.CanonicalPath(real), "test.db")))
            {
                Action refused = () => { using var db = new LiteDatabase(linked); };
                refused.Should().Throw<IOException>().WithMessage("*network storage (nfs4)*");
            }
        }
#endif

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

        private sealed class WarningListener : System.Diagnostics.TraceListener
        {
            private readonly string _file;
            internal readonly List<string> Warnings = new List<string>();
            internal WarningListener(string file) => _file = file;
            public override void TraceEvent(System.Diagnostics.TraceEventCache eventCache, string source, System.Diagnostics.TraceEventType eventType, int id, string format, params object[] args)
            {
                var message = args == null ? format : string.Format(format, args);
                if (eventType == System.Diagnostics.TraceEventType.Warning && message.Contains(_file)) lock (Warnings) Warnings.Add(message);
            }
            public override void Write(string message) { }
            public override void WriteLine(string message) { }
        }

        private static IEnumerable<Exception> Flatten(Exception error)
        {
            for (var current = error; current != null; current = current.InnerException) yield return current;
        }

        private static BsonDocument Info(LiteDatabase db) => db.GetCollection("$database").FindAll().Single();
    }
}
