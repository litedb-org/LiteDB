#if !NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Native admission on real storage, across processes (D-23, docs/storage-support.md). The storage-matrix CI job
    /// mounts a file system and sets LITEDB_STORAGE_DIR (a writable directory on it), LITEDB_STORAGE_EXPECT (native,
    /// network, virtual, or abi-less for a platform without the native lock ABI), LITEDB_STORAGE_FS (the expected file system name) and, for a FUSE mount,
    /// LITEDB_STORAGE_LOCKS (enforced, or ignored for a lock-forwarding mount). Without them these tests are skipped.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class RealStorageAdmission_Tests : IDisposable
    {
        private static readonly string Root = Environment.GetEnvironmentVariable("LITEDB_STORAGE_DIR");
        private static readonly string Expect = Environment.GetEnvironmentVariable("LITEDB_STORAGE_EXPECT");
        private static readonly string FileSystem = Environment.GetEnvironmentVariable("LITEDB_STORAGE_FS");
        private static readonly string Locks = Environment.GetEnvironmentVariable("LITEDB_STORAGE_LOCKS");
        private readonly string _directory;
        private string Filename => Path.Combine(_directory, "test.db");

        public RealStorageAdmission_Tests()
        {
            if (string.IsNullOrEmpty(Root)) return;
            _directory = Path.Combine(Root, "litedb-storage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        public void Dispose()
        {
            if (_directory == null) return;
            try { Directory.Delete(_directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [StorageMatrixFact("native")]
        public async Task Local_storage_gets_native_admission_across_processes()
        {
            Classify().Should().Be("Native|" + FileSystem);
            using (var writer = new LiteDatabase(Filename))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                Info(writer)["nativeAdmission"].AsString.Should().Be("on");
                await MvccProcess.Run("direct-host-direct-refused", Filename, null);
                await MvccProcess.Run("direct-host-readonly-direct-refused", Filename, null);
                // A rebuild renames a new file into place (FAT file IDs change): this process keeps joining, others stay out.
                writer.Rebuild();
                using (var join = new LiteDatabase(Filename)) join.GetCollection("docs").Count().Should().Be(1);
                await MvccProcess.Run("direct-host-direct-refused", Filename, null);
                // Also when the installation failed, with the original put back or with the new file left in place (#1958).
                foreach (var phases in new[] { new[] { "after-temp-install" }, new[] { "after-temp-install", "before-source-rollback" } })
                {
                    FailedRebuild(writer, phases);
                    writer.GetCollection("docs").Count().Should().Be(1);
                    using (var join = new LiteDatabase(Filename)) join.GetCollection("docs").Count().Should().Be(1);
                    await MvccProcess.Run("direct-host-direct-refused", Filename, null);
                }
            }
            // D-24: read-only Direct processes coexist; a writer is refused next to them.
            using (var reader = new LiteDatabase(new ConnectionString { Filename = Filename, ReadOnly = true }))
            {
                Info(reader)["nativeAdmission"].AsString.Should().Be("on");
                await MvccProcess.Run("direct-host-readonly-direct-open", Filename, null);
                await MvccProcess.Run("direct-host-direct-refused", Filename, null);
                reader.GetCollection("docs").Count().Should().Be(1);
            }
            await MvccProcess.Run("direct-host-direct-open", Filename, null);
        }

        internal static void FailedRebuild(LiteDatabase db, params string[] phases)
        {
            RebuildService.SimulateInstallFailure = phase =>
            {
                if (phases.Contains(phase)) throw new IOException("injected " + phase);
            };
            try
            {
                var error = ((Action)(() => db.Rebuild())).Should().Throw<IOException>().WithMessage("injected after-temp-install").Which;
                error.Data.Contains(RebuildService.ReopenErrorDataKey).Should().BeFalse("" + error.Data[RebuildService.ReopenErrorDataKey]);
            }
            finally { RebuildService.SimulateInstallFailure = null; }
        }

        // D-27 on a real platform without the native lock ABI (glibc 2.27 on 32-bit ARM, the abi-less leg of the
        // storage-linux-arm32 CI job): Direct, a rebuild and legacy Shared open without native admission, the
        // database warns once with reason "platform" (its rebuild copy does not), nothing native is created next to
        // it (no .litedb-admission directory), and another process opens it after this one closes.
        [StorageMatrixFact("abi-less")]
        public async Task A_platform_without_the_native_lock_abi_opens_with_one_warning_and_no_admission_files()
        {
            DatabaseFileIdentity.PlatformSupported.Should().BeFalse("this leg runs where the native lock ABI is missing");
            var full = Path.GetFullPath(Filename);
            var reports = new List<string>();
            AdmissionDiagnostics.Reports = (file, storageClass, fileSystem, reason) =>
            {
                if (Path.GetDirectoryName(file) == Path.GetDirectoryName(full))
                    lock (reports) reports.Add(Path.GetFileName(file) + "|" + storageClass + "|" + fileSystem + "|" + reason);
            };
            try
            {
                using (var writer = new LiteDatabase(Filename))
                {
                    writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                    Info(writer)["nativeAdmissionOff"].AsString.Should().StartWith("unsupported platform");
                    writer.Rebuild();
                    writer.GetCollection("docs").Count().Should().Be(1);
                }
                using (var shared = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared, SharedOneFile = false }))
                {
                    shared.GetCollection("docs").Count().Should().Be(1);
                    Info(shared)["nativeAdmissionOff"].AsString.Should().StartWith("unsupported platform");
                }
            }
            finally { AdmissionDiagnostics.Reports = null; }
            await MvccProcess.Run("direct-host-direct-open", Filename, null);
            Directory.Exists(Path.Combine(_directory, ".litedb-admission")).Should().BeFalse("no native admission file is made without the ABI");
            reports.Should().Equal("test.db|local|" + FileSystem + "|platform");
        }

        [StorageMatrixFact("network", "virtual")]
        public async Task Network_and_virtual_storage_is_refused_unless_opted_in()
        {
            Classify().Should().Be((Expect == "network" ? "Network|" : "Virtual|") + FileSystem);
            Action create = () => { using var db = new LiteDatabase(Filename); };
            create.Should().Throw<IOException>().Which.Message.Should().Contain(Expect + " storage (" + FileSystem + ")")
                .And.Contain("Admission=unsafe-shared-storage");
            File.Exists(Filename).Should().BeFalse("a refused create must not leave an empty database file");
            await MvccProcess.Run("direct-host-storage-refused", Filename, null);
            using (var db = new LiteDatabase(new ConnectionString { Filename = Filename, Admission = AdmissionMode.UnsafeSharedStorage }))
            {
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                Info(db)["nativeAdmissionOff"].AsString.Should().StartWith("unsafe-shared-storage: " + Expect + " storage (" + FileSystem + ")");
                // The rebuild's temporary database is on the same storage.
                db.Rebuild();
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
            }
            using (var shared = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared, Admission = AdmissionMode.UnsafeSharedStorage }))
            {
                shared.GetCollection("docs").Count().Should().Be(2);
                shared.Rebuild();
                shared.GetCollection("docs").Count().Should().Be(2);
            }
            await MvccProcess.Run("direct-host-storage-refused", Filename, null);
            await MvccProcess.Run("direct-host-unsafe-open", Filename, null);
        }

        // The SETLK trial of the enforcement probe, with the storage class forced to native: a lock-forwarding FUSE
        // mount grants the second description's lock (F_OFD_GETLK still reports a conflict), a default FUSE mount
        // keeps its locks kernel-local and enforces them within the mount.
        [StorageMatrixFact("virtual")]
        public void The_enforcement_probe_detects_storage_that_grants_a_conflicting_lock()
        {
            if (string.IsNullOrEmpty(Locks)) return;
            using (var seed = new LiteDatabase(new ConnectionString { Filename = Filename, Admission = AdmissionMode.UnsafeSharedStorage }))
                seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            using var forced = AdmissionTestHooks.Volume(DatabaseFileIdentity.CanonicalPath(Filename), StorageClass.Native, FileSystem);
            // Legacy Shared takes a shared admission, so its trial runs on the probe byte, not the admission byte.
            var shared = new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared, SharedOneFile = false };
            if (Locks == "ignored")
            {
                Action open = () => { using var db = new LiteDatabase(Filename); };
                open.Should().Throw<IOException>().Which.Message.Should().Contain("does not enforce byte-range locks");
                Action openShared = () => { using var db = new LiteDatabase(shared); db.GetCollection("docs").Count(); };
                openShared.Should().Throw<IOException>().Which.Message.Should().Contain("does not enforce byte-range locks");
                using var optIn = new LiteDatabase(new ConnectionString { Filename = Filename, Admission = AdmissionMode.UnsafeSharedStorage });
                Info(optIn)["nativeAdmissionOff"].AsString.Should().EndWith("ignored-locks");
            }
            else
            {
                using (var db = new LiteDatabase(Filename))
                    Info(db)["nativeAdmission"].AsString.Should().Be("on");
                using var sharedDb = new LiteDatabase(shared);
                Info(sharedDb)["nativeAdmission"].AsString.Should().Be("on");
            }
        }

        private string Classify()
        {
            var probe = Path.Combine(DatabaseFileIdentity.CanonicalPath(_directory), "probe.bin");
            File.WriteAllBytes(probe, new byte[] { 1 });
            try
            {
                using var handle = DatabaseFileIdentity.Open(probe, true, false);
                var volume = DatabaseVolumePolicy.Classify(handle, probe);
                return volume.Class + "|" + volume.FileSystem;
            }
            finally { File.Delete(probe); }
        }

        private static BsonDocument Info(LiteDatabase db) => db.GetCollection("$database").FindAll().Single();
    }

    /// <summary>Runs only in the storage-matrix CI job, on a mount whose LITEDB_STORAGE_EXPECT is one of <c>expected</c>.</summary>
    public sealed class StorageMatrixFactAttribute : FactAttribute
    {
        public StorageMatrixFactAttribute(params string[] expected)
        {
            var root = Environment.GetEnvironmentVariable("LITEDB_STORAGE_DIR");
            var expect = Environment.GetEnvironmentVariable("LITEDB_STORAGE_EXPECT");
            if (string.IsNullOrEmpty(root)) Skip = "Storage-matrix test: set LITEDB_STORAGE_DIR and LITEDB_STORAGE_EXPECT (CI storage-matrix job).";
            else if (!expected.Contains(expect)) Skip = "Storage-matrix test for " + string.Join("/", expected) + " storage; this mount is " + expect + ".";
        }
    }
}
#endif
