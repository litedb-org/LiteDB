using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    [Collection("DirectProcessHost")]
    public class DirectHostSafety_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-direct-safety-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        public DirectHostSafety_Tests() => Directory.CreateDirectory(_directory);

        [Fact]
        public void Failed_first_open_releases_native_admission_for_correct_password()
        {
            using (var db = new LiteDatabase(new ConnectionString { Filename = Filename, Password = "secret" }))
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            Action bad = () => { using var db = new LiteDatabase(Filename); };
            bad.Should().Throw<LiteException>();
            using var good = new LiteDatabase(new ConnectionString { Filename = Filename, Password = "secret" });
            Assert.NotNull(good.GetCollection("docs").FindById(1));
        }

        [Fact]
        public void Fatal_storage_failure_stops_all_facades_and_refuses_attach_until_last_release()
        {
            using (var seed = new LiteDatabase(Filename)) seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            using (var first = new LiteEngine(Filename))
            using (var second = new LiteEngine(Filename))
            {
                first.SimulateDiskWriteFail = page => throw new IOException("injected write failure");
                Action write = () => first.Insert("docs", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
                write.Should().Throw<IOException>();
                Action peer = () => second.Insert("docs", new[] { new BsonDocument { ["_id"] = 3 } }, BsonAutoId.Int32);
                peer.Should().Throw<IOException>();
                Action attach = () => { using var third = new LiteEngine(Filename); };
                attach.Should().Throw<IOException>();
            }
            using var cold = new LiteDatabase(Filename);
            Assert.NotNull(cold.GetCollection("docs").FindById(1));
            Assert.Null(cold.GetCollection("docs").FindById(2));
            Assert.Null(cold.GetCollection("docs").FindById(3));
        }

        [Fact]
        public async Task Independent_threads_commit_and_rollback_without_cross_facade_visibility()
        {
            using var first = new LiteDatabase(Filename);
            using var second = new LiteDatabase(Filename);
            first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 0 });
            using var begun = new ManualResetEventSlim();
            using var finished = new ManualResetEventSlim();
            var owner = Task.Run(() =>
            {
                first.BeginTrans();
                first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                begun.Set();
                if (!finished.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                first.Rollback().Should().BeTrue();
            });
            try
            {
                begun.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                Assert.Null(second.GetCollection("docs").FindById(1));
                second.GetCollection("other").Insert(new BsonDocument { ["_id"] = 2 });
            }
            finally { finished.Set(); }
            await owner;
            Assert.NotNull(first.GetCollection("other").FindById(2));
            Assert.Null(first.GetCollection("docs").FindById(1));
        }

        [Fact]
        public void Disposing_a_peer_does_not_rollback_the_surviving_facades_transaction()
        {
            using (var first = new LiteDatabase(Filename))
            using (var second = new LiteDatabase(Filename))
            {
                second.BeginTrans();
                second.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                first.Dispose();
                second.Commit().Should().BeTrue();
            }
            using var cold = new LiteDatabase(Filename);
            Assert.NotNull(cold.GetCollection("docs").FindById(1));
        }

        [Fact]
        public void Reentrant_open_from_final_checkpoint_cannot_create_a_second_storage_core()
        {
            var observed = 0;
            var settings = new EngineSettings { Filename = Filename };
            settings.CheckpointStage = stage =>
            {
                if (Interlocked.Exchange(ref observed, 1) != 0) return;
                Action reenter = () => { using var other = new LiteEngine(Filename); };
                reenter.Should().Throw<InvalidOperationException>().WithMessage("*closing*");
            };
            using (var engine = new LiteEngine(settings))
                engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            observed.Should().Be(1);
            using var cold = new LiteDatabase(Filename);
            Assert.NotNull(cold.GetCollection("docs").FindById(1));
        }

        // D-23 (2026-12-21): network, virtual and unknown storage is refused by default. A refused create
        // leaves neither the database nor a path-fence file behind, and the refusal names the opt-in.
        [Fact]
        public void Network_storage_refuses_create_and_open_by_default()
        {
            var canonical = DatabaseFileIdentity.CanonicalPath(Filename);
            using (AdmissionTestHooks.UnsupportedVolume(canonical))
            {
                Action create = () => { using var db = new LiteDatabase(Filename); };
                var refusal = create.Should().Throw<IOException>().Which;
                refusal.Message.Should().Contain("network storage (nfs4)").And.Contain("Admission=unsafe-shared-storage").And.NotContain("another process");
                File.Exists(Filename).Should().BeFalse("a refused create must not leave an empty database file");
                Directory.Exists(Path.Combine(_directory, ".litedb-admission")).Should().BeFalse("a refused create must not leave a path fence");
            }
            using (var seed = new LiteDatabase(Filename)) seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            using (AdmissionTestHooks.UnsupportedVolume(canonical))
            {
                Action open = () => { using var db = new LiteDatabase(Filename); };
                open.Should().Throw<IOException>().WithMessage("*network storage (nfs4)*Admission=unsafe-shared-storage*");
                Action readOnly = () => { using var db = new LiteDatabase(new ConnectionString { Filename = Filename, ReadOnly = true }); };
                readOnly.Should().Throw<IOException>().WithMessage("*network storage*");
            }
        }

        // D-23 opt-in: the storage opens as dev and 5.0.21 did across processes, with the process host, and
        // $database says why there is no native admission.
        [Fact]
        public void Network_storage_opens_creates_and_rebuilds_with_the_unsafe_shared_storage_opt_in()
        {
            // The whole directory, so that the rebuild's temporary file is on that storage too.
            var directory = Path.GetDirectoryName(DatabaseFileIdentity.CanonicalPath(Filename));
            using (AdmissionTestHooks.VolumeUnder(directory, StorageClass.Network, "nfs4"))
            {
                using (var db = new LiteDatabase(OptIn(Filename)))
                {
                    db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                    AdmissionOff(db).Should().Be("unsafe-shared-storage: network storage (nfs4), network");
                    db.Checkpoint();
                    db.Rebuild();
                    db.GetCollection("docs").Count().Should().Be(1);
                }
                using var reopened = new LiteDatabase(OptIn(Filename));
                Assert.NotNull(reopened.GetCollection("docs").FindById(1));
            }
            using var good = new LiteDatabase(Filename);
            Admission(good).Should().Be("on");
            good.GetCollection("docs").Count().Should().Be(1);
        }

        [Fact]
        public void Unknown_and_virtual_storage_open_read_only_and_writable_only_with_the_opt_in()
        {
            using (var seed = new LiteDatabase(Filename))
                seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            var canonical = DatabaseFileIdentity.CanonicalPath(Filename);
            foreach (var (storageClass, name, text) in new[] { (StorageClass.Unknown, "0x1234", "unknown locality"), (StorageClass.Virtual, "fuse.sshfs", "virtual storage") })
            {
                using (AdmissionTestHooks.UnsupportedVolume(canonical, storageClass, name))
                {
                    Action open = () => { using var db = new LiteDatabase(Filename); };
                    open.Should().Throw<IOException>().Which.Message.Should().Contain(text).And.Contain(name);
                    using (var db = new LiteDatabase(OptIn(Filename)))
                    {
                        db.GetCollection("docs").Count().Should().Be(1);
                        AdmissionOff(db).Should().StartWith("unsafe-shared-storage: ").And.Contain(name);
                    }
                    var readOnlyConnection = OptIn(Filename);
                    readOnlyConnection.ReadOnly = true;
                    using var readOnly = new LiteDatabase(readOnlyConnection);
                    readOnly.GetCollection("docs").Count().Should().Be(1);
                    AdmissionOff(readOnly).Should().StartWith("unsafe-shared-storage: ");
                }
            }
        }

        [Fact]
        public void Unsupported_platform_creates_opens_and_rebuilds_without_native_admission()
        {
            var full = Path.GetFullPath(Filename);
            using (AdmissionTestHooks.UnsupportedPlatform(full)) // 32-bit ARM, x86 Linux, FreeBSD, ...
            {
                using (var db = new LiteDatabase(Filename))
                {
                    db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                    AdmissionOff(db).Should().StartWith("unsupported platform");
                    db.Rebuild();
                }
                using (var reopened = new LiteDatabase(Filename))
                    Assert.NotNull(reopened.GetCollection("docs").FindById(1));
                using var shared = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared });
                shared.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                AdmissionOff(shared).Should().StartWith("unsupported platform");
            }
            using var good = new LiteDatabase(Filename);
            Admission(good).Should().Be("on");
            good.GetCollection("docs").Count().Should().Be(2);
        }

        // D-26 (delegated): legacy Shared's named mutex and -lock flock do not reach across hosts or VMs either,
        // so the default refusal covers Shared too; with the opt-in it keeps the legacy protocol as before.
        [Fact]
        public void Shared_on_network_storage_is_refused_and_keeps_the_legacy_protocol_with_the_opt_in()
        {
            var canonical = DatabaseFileIdentity.CanonicalPath(Filename);
            using (AdmissionTestHooks.UnsupportedVolume(canonical))
            {
                // Before: a refused Shared create left .litedb-admission/path-<sha1>.lock (the path fence came first).
                foreach (var oneFile in new bool?[] { null, false })
                {
                    Action refused = () => { using var db = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared, SharedOneFileOverride = oneFile }); };
                    refused.Should().Throw<IOException>().WithMessage("*network storage*Admission=unsafe-shared-storage*");
                    Directory.GetFileSystemEntries(_directory).Should().BeEmpty("a refused create must leave the directory unchanged");
                }
                var connection = OptIn(Filename, ConnectionType.Shared);
                using var first = new LiteDatabase(connection);
                using var second = new LiteDatabase(connection);
                first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                Assert.NotNull(second.GetCollection("docs").FindById(1));
                AdmissionOff(first).Should().StartWith("unsafe-shared-storage: network storage");
            }
            using var shared = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared });
            Admission(shared).Should().Be("on");
            shared.GetCollection("docs").Count().Should().Be(1);
        }

        [Fact]
        public void Refused_create_leaves_no_file_and_names_no_other_process()
        {
            var canonical = DatabaseFileIdentity.CanonicalPath(Filename);
            using (AdmissionTestHooks.UnsupportedVolume(canonical))
            {
                // Without allowUnqualified, admission refuses even with the opt-in (Shared one-file does).
                var settings = new EngineSettings { Filename = Filename, Admission = AdmissionMode.UnsafeSharedStorage };
                Action admit = () => { using var admission = NativeAdmission.Open(settings, shared: false); };
                var refusal = admit.Should().Throw<IOException>().Which;
                refusal.Message.Should().Contain("network storage").And.NotContain("another process");
                File.Exists(Filename).Should().BeFalse("a refused create must not leave an empty database file");
            }
        }

#if NET8_0_OR_GREATER
        // D-23: Shared one-file requires native admission. Off native storage an explicit one-file open refuses
        // before creating the file, even with the opt-in; the legacy protocol opens there with the opt-in.
        [OneFileFact]
        public void Explicit_one_file_on_unqualified_storage_refuses_without_creating_the_file()
        {
            var canonical = DatabaseFileIdentity.CanonicalPath(Filename);
            using (AdmissionTestHooks.UnsupportedVolume(canonical))
            {
                foreach (var admission in new[] { AdmissionMode.Native, AdmissionMode.UnsafeSharedStorage })
                {
                    Action open = () => { using var engine = new SharedEngine(new EngineSettings { Filename = Filename, SharedOneFile = true, Admission = admission }); };
                    var refusal = open.Should().Throw<IOException>().Which;
                    refusal.Message.Should().Contain("network storage").And.NotContain("another process");
                    refusal.Message.Should().Contain("Shared One File=true").And.Contain("legacy Shared coordination");
                    File.Exists(Filename).Should().BeFalse("a refused create must not leave an empty database file");
                }
                using (var legacy = new LiteDatabase(OptIn(Filename, ConnectionType.Shared)))
                {
                    legacy.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                    AdmissionOff(legacy).Should().StartWith("unsafe-shared-storage: ");
                }
            }
            // The file now has legacy coordination; switching it to one-file is an offline step.
            using var legacyAgain = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared });
            Admission(legacyAgain).Should().Be("on");
            legacyAgain.GetCollection("docs").Count().Should().Be(1);
        }
#endif

        // D-23 with phase 4: a Direct connection without native admission still serves
        // transaction handles (commit and rollback).
        [Fact]
        public void Transaction_handles_work_without_native_admission()
        {
            var canonical = DatabaseFileIdentity.CanonicalPath(Filename);
            using (AdmissionTestHooks.UnsupportedVolume(canonical))
            using (var db = new LiteDatabase(OptIn(Filename)))
            {
                AdmissionOff(db).Should().StartWith("unsafe-shared-storage: ");
                using (var tx = db.BeginTransaction())
                {
                    tx.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                    tx.Commit();
                }
                using (var tx = db.BeginTransaction())
                {
                    tx.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                    tx.Rollback();
                }
                db.GetCollection("docs").Count().Should().Be(1);
            }
            using var cold = new LiteDatabase(Filename);
            Assert.NotNull(cold.GetCollection("docs").FindById(1));
            Assert.Null(cold.GetCollection("docs").FindById(2));
        }

        private static ConnectionString OptIn(string filename, ConnectionType connection = ConnectionType.Direct) =>
            new ConnectionString { Filename = filename, Connection = connection, Admission = AdmissionMode.UnsafeSharedStorage };

        private static string Admission(LiteDatabase db) => db.GetCollection("$database").FindAll().Single()["nativeAdmission"].AsString;

        private static string AdmissionOff(LiteDatabase db)
        {
            var info = db.GetCollection("$database").FindAll().Single();
            info["nativeAdmission"].AsString.Should().Be("off");
            return info["nativeAdmissionOff"].AsString;
        }

        [Fact]
        public void Disposing_a_peer_after_its_commit_released_does_not_release_the_threads_newer_lease()
        {
            // A1-3-01: DisposeOwner snapshots a committed-but-unreleased transaction, the owner's
            // release wins, and the same thread then takes a lease on a surviving facade. The
            // stale Dispose must not release that newer lease (leases are keyed by thread).
            using (var seed = new LiteDatabase(Filename))
            {
                seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                seed.Checkpoint();
            }

            var peer = new LiteDatabase(Filename);
            var survivor = new LiteDatabase(Filename);
            var peerEngine = GetEngine(peer);
            var survivorEngine = GetEngine(survivor);
            using var commitStateSet = new ManualResetEventSlim();
            using var releaseCommit = new ManualResetEventSlim();
            using var cleanupEntered = new ManualResetEventSlim();
            using var allowCleanup = new ManualResetEventSlim();
            using var survivorReady = new ManualResetEventSlim();
            using var releaseSurvivorCommit = new ManualResetEventSlim();
            var commitResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Thread worker = null;
            TransactionService.AfterCommitStateSet = transaction =>
            {
                if (Thread.CurrentThread != worker || commitStateSet.IsSet) return;
                commitStateSet.Set();
                releaseCommit.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            };
            peerEngine.GetMonitor().BeforeOwnerTransactionCleanup = _ =>
            {
                cleanupEntered.Set();
                allowCleanup.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            };
            Task rebuild = null;
            try
            {
                worker = new Thread(() =>
                {
                    try
                    {
                        peer.BeginTrans().Should().BeTrue();
                        peer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 99 });
                        // Pauses after the state became Committed, before the registration is released.
                        peer.Commit().Should().BeTrue();
                        survivor.BeginTrans().Should().BeTrue();
                        survivor.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                        survivorReady.Set();
                        releaseSurvivorCommit.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                        commitResult.SetResult(survivor.Commit());
                    }
                    catch (Exception error) { commitResult.TrySetException(error); }
                });
                worker.Start();
                commitStateSet.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();

                // Dispose captures the committed transaction while it is still registered.
                var dispose = Task.Run(peer.Dispose);
                cleanupEntered.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
                releaseCommit.Set();
                survivorReady.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
                allowCleanup.Set();
                dispose.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();

                // The survivor's transaction is still active and still holds its one lease.
                survivorEngine.GetMonitor().Transactions.Should().ContainSingle(t => t.State == TransactionState.Active);
                GetLocker(survivorEngine).TransactionsCount.Should().Be(1,
                    "the peer's Dispose did not remove the committed transaction, so it owns no lease to release");

                // Rebuild therefore waits for the survivor's transaction instead of discarding it.
                rebuild = Task.Run(() => survivor.Rebuild());
                rebuild.Wait(TimeSpan.FromMilliseconds(500)).Should().BeFalse(
                    "rebuild must remain excluded by the survivor's active transaction");
            }
            finally
            {
                TransactionService.AfterCommitStateSet = null;
                peerEngine.GetMonitor().BeforeOwnerTransactionCleanup = null;
                releaseCommit.Set();
                allowCleanup.Set();
                releaseSurvivorCommit.Set();
                worker?.Join(TimeSpan.FromSeconds(30));
            }

            commitResult.Task.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            commitResult.Task.Result.Should().BeTrue();
            rebuild.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            survivor.Dispose();

            using var cold = new LiteDatabase(Filename);
            cold.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x)
                .Should().Equal(1, 2, 99);
        }

        private static LiteEngine GetEngine(LiteDatabase database) =>
            (LiteEngine)typeof(LiteDatabase).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(database);

        private static LockService GetLocker(LiteEngine engine) =>
            (LockService)typeof(LiteEngine).GetField("_locker", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);

#if !NETFRAMEWORK
        [Fact]
        public void Hard_links_are_refused_without_rewriting_data_or_creating_alias_wal()
        {
            using (var seed = new LiteDatabase(Filename)) seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            var alias = Path.Combine(_directory, "hardlink.db");
            var windows = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows);
            (windows ? CreateHardLink(alias, Filename, IntPtr.Zero) : Link(Filename, alias) == 0).Should().BeTrue();
            var before = File.ReadAllBytes(Filename);
            Action open = () => { using var db = new LiteDatabase(alias); };
            open.Should().Throw<IOException>().WithMessage("*Hard-linked*");
            File.ReadAllBytes(Filename).Should().Equal(before);
            File.Exists(FileHelper.GetLogFile(alias)).Should().BeFalse();
            File.Delete(alias);
            using var restored = new LiteDatabase(Filename);
            Assert.NotNull(restored.GetCollection("docs").FindById(1));
        }

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
        private static extern int Link(string original, string alias);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool CreateHardLink(string alias, string original, IntPtr reserved);

        [Fact]
        public void Symlink_aliases_share_canonical_storage_and_separate_alias_wal_is_rejected()
        {
            using var first = new LiteDatabase(Filename);
            first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            var alias = Path.Combine(_directory, "alias.db");
            File.CreateSymbolicLink(alias, Filename);
            using (var second = new LiteDatabase(alias)) Assert.NotNull(second.GetCollection("docs").FindById(1));
            File.WriteAllBytes(FileHelper.GetLogFile(alias), new byte[] { 1, 2, 3 });
            Action open = () => { using var rejected = new LiteDatabase(alias); };
            open.Should().Throw<IOException>().WithMessage("*separate WAL*");
            Assert.NotNull(first.GetCollection("docs").FindById(1));
        }
#endif
        // Releases this directory's idle Shared participants first (phase 5 linger) and retries Windows deletes.
        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);
    }
}
