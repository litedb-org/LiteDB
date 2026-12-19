using LiteDB;
using LiteDB.Client.Shared;

internal static class SharedOneFileHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (SharedDarwinAllocationHarness.TryRun(mode, filename, args)) return true;
        if (SharedOfflineUpgradeHarness.TryRun(mode, filename, args)) return true;
        if (SharedOneFileMaintenanceHarness.TryRun(mode, filename, args)) return true;
        if (SharedOneFileTruncateHarness.TryRun(mode, filename, args)) return true;
        if (SharedWriterTenureHarness.TryRun(mode, filename, args)) return true;
        if (SharedRequestAdmissionHarness.TryRun(mode, filename, args)) return true;
        if (SharedOneFileProductionReuseHarness.TryRun(mode, filename, args)) return true;
        if (SharedOneFileWarmHarness.TryRun(mode, filename, args)) return true;
        if (SharedOneFileOwnershipHarness.TryRun(mode, filename, args)) return true;
        if (SharedOneFileReuseHarness.TryRun(mode, filename, args)) return true;
        if (SharedOneFileLingerHarness.TryRun(mode, filename, args)) return true;
        if (SharedExclusiveRequestHarness.TryRun(mode, filename, args)) return true;
        if (SharedOneFileSplitHarness.TryRun(mode, filename, args)) return true;
        if (SharedOneFileSplitShmHarness.TryRun(mode, filename, args)) return true;
        if (SharedSidecarMountHarness.TryRun(mode, filename, args)) return true;
        if (mode == "one-file-mutation-cut")
        {
            using var engine = new SharedEngine(new LiteDB.Engine.EngineSettings
            { Filename = filename, SharedOneFile = true, TransactionPageLimit = 1 });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            if (args[4] == "version-reset") db.GetCollection("docs").Update(new BsonDocument
                { ["_id"] = 1, ["value"] = 1, ["payload"] = new string('x', 1024) });
            else db.BeginTrans();
            SharedMemoryReaderTable.PublicationStage = stage =>
            {
                if (stage != args[4]) return;
                Console.WriteLine("ready");
                Console.ReadLine();
            };
            try
            {
                if (args[4] == "version-reset") db.Checkpoint();
                else
                    for (var revision = 1; revision < 5; revision++)
                        for (var id = 1; id <= 160; id++) db.GetCollection("docs").Update(new BsonDocument
                            { ["_id"] = id, ["value"] = revision, ["payload"] = new string('x', 1024) });
            }
            finally { SharedMemoryReaderTable.PublicationStage = null; }
            return true;
        }
        if (mode == "one-file-allocation-cut")
        {
            using var engine = new SharedEngine(new LiteDB.Engine.EngineSettings
            { Filename = filename, SharedOneFile = true, Password = args[3] == "-" ? null : args[3],
                TransactionPageLimit = 1, CompactStorage = CompactStorageMode.Legacy });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.BeginTrans();
            for (var id = 400; id < 460; id++) db.GetCollection("abort").Insert(new BsonDocument
            { ["_id"] = id, ["value"] = 9, ["payload"] = new string('x', 2500) });
            Console.WriteLine("ready");
            Console.ReadLine();
            db.Rollback();
            return true;
        }
        if (mode == "one-file-commit-cut")
        {
            using var engine = new SharedEngine(new LiteDB.Engine.EngineSettings { Filename = filename, SharedOneFile = true });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.BeginTrans();
            var pin = engine.Pin;
            SharedMemoryReaderTable.PublicationStage = stage =>
            {
                if (stage != args[4]) return;
                Console.WriteLine("ready");
                Console.ReadLine();
            };
            try
            {
                db.GetCollection("docs").Update(new BsonDocument { ["_id"] = 1, ["value"] = 1, ["payload"] = new string('x', 1024) });
                db.Commit();
                if (args[4] == "writer-end") { pin!.RequestRelease(false); pin.WaitReleased(); }
            }
            finally { SharedMemoryReaderTable.PublicationStage = null; }
            return true;
        }
        if (mode == "one-file-review-attach")
        {
            SharedMemoryAuthority.BootstrapStage = stage =>
            {
                if (stage != "before-storage") return;
                Console.WriteLine("attached");
                Console.ReadLine();
            };
            LiteDB.Engine.EngineState.SimulateProcessCrash = stage =>
            {
                if (stage != "startup-before-tail-trim") return;
                using var probe = new SharedRangeLocks(SharedMemoryAuthority.PathFor(filename));
                try
                {
                    probe.EnterWrite();
                    Console.WriteLine("WRITE-free");
                    probe.ExitWrite();
                }
                catch (IOException error) when (error.Message == "Shared main mutex / WRITE ownership mismatch.")
                { Console.WriteLine("WRITE-held"); }
            };
            try
            {
                using var engine = new SharedEngine(new LiteDB.Engine.EngineSettings { Filename = filename, SharedOneFile = true });
            }
            finally
            {
                SharedMemoryAuthority.BootstrapStage = null;
                LiteDB.Engine.EngineState.SimulateProcessCrash = null;
            }
            Console.WriteLine("done");
            return true;
        }
        if (mode == "one-file-linger-rebuild")
        {
            using (var db = new LiteDatabase(new ConnectionString
            { Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = 60000 }))
            {
                db.GetCollection("docs").FindById(1);
                var shared = LiteDB.Tests.DatabaseEngine.Shared(db);
                var parked = typeof(SharedProtectedSnapshot).GetField("_engine", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (parked.GetValue(shared.MappedReaderTable.ProtectedSnapshot) == null) throw new Exception("No protected engine was retained");
                db.Rebuild();
                if (parked.GetValue(shared.MappedReaderTable.ProtectedSnapshot) != null) throw new Exception("Rebuild retained old snapshot storage");
            }
            LiteDatabase.ReleaseIdle(filename);
            Console.WriteLine("done");
            return true;
        }
        if (mode == "one-file-linger-change")
        {
            using (var db = new LiteDatabase(new ConnectionString
            { Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = 0 }))
                db.GetCollection("docs").Update(new BsonDocument { ["_id"] = 1, ["value"] = "changed" });
            Console.WriteLine("done");
            return true;
        }
        if (mode == "one-file-linger-read")
        {
            // A cold writable attach that only reads: content words stay unchanged.
            using (var db = new LiteDatabase(new ConnectionString
            { Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = 0 }))
                Console.WriteLine(db.GetCollection("docs").FindById(1)?["value"].AsString ?? "missing");
            Console.WriteLine("done");
            return true;
        }
        if (mode == "one-file-linger-idle")
        {
            using (var db = new LiteDatabase(new ConnectionString
            { Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = 60000 }))
            {
                db.CheckpointSize = 1000;
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "acknowledged" });
                db.GetCollection("docs").EnsureIndex("value");
            }
            // The write request checkpoints at Dispose and lingers (only a clean participant
            // lingers); the read request reuses it and leaves it idle until exit.
            using (var db = new LiteDatabase(new ConnectionString
            { Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = 60000 }))
                db.GetCollection("docs").FindById(1);
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                // A clean idle participant opens no storage at exit; it only retires the authority.
                if (stage == "write") File.WriteAllText(filename + ".exit-storage", "opened");
                if (stage == "retired") File.WriteAllText(filename + ".exit-retired", "retired");
            };
            Console.WriteLine("idle");
            Console.ReadLine();
            Console.WriteLine("done");
            return true;
        }
        if (mode == "one-file-linger-exit-stuck")
        {
            // Linger slice S3a, P10: the idle participant's drain is running on the drain worker
            // and never finishes; exit must not wait for it longer than its bound.
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage != "begin") return;
                Console.WriteLine("draining:" + System.Threading.Thread.CurrentThread.Name);
                new System.Threading.ManualResetEventSlim().Wait();
            };
            using (var db = new LiteDatabase(new ConnectionString
            { Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = 100 }))
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "acknowledged" });
            Console.ReadLine();
            Console.WriteLine("done");
            return true;
        }
        if (mode.StartsWith("one-file-facade-", StringComparison.Ordinal))
        {
            try
            {
                using var engine = new SharedEngine(new LiteDB.Engine.EngineSettings { Filename = filename, SharedOneFile = true, Password = args[3] == "-" ? null : args[3] });
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                if (mode.EndsWith("refused", StringComparison.Ordinal)) throw new Exception("Conflicting open admitted");
                if (mode.EndsWith("hold", StringComparison.Ordinal))
                {
                    db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "acknowledged" });
                    db.GetCollection("docs").EnsureIndex("value");
                    db.BeginTrans();
                    db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                    Console.WriteLine("ready");
                    Console.ReadLine();
                    db.Rollback();
                }
            }
            catch (IOException) when (mode.EndsWith("refused", StringComparison.Ordinal)) { }
            Console.WriteLine("done");
            return true;
        }
        if (mode == "one-file-reader-hold")
        {
            var table = SharedMemoryReaderTable.Open(new LiteDB.Engine.EngineSettings { Filename = filename, SharedOneFile = true });
            using var facade = new SharedMemoryReaders(table);
            using var reader = facade.Register(11);
            Console.WriteLine("ready");
            Console.WriteLine(table.Authority.Slot + ":" + table.Authority.Incarnation);
            Console.ReadLine();
            Console.WriteLine("done");
            return true;
        }
        if (mode == "one-file-publication-hold")
        {
            Action<string> pause = stage =>
            {
                if (stage != args[4]) return;
                Console.WriteLine("ready");
                Console.ReadLine();
            };
            SharedMemoryReaderTable.PublicationStage = pause;
            LiteDB.Engine.EngineState.SimulateProcessCrash = pause;
            try
            {
                using var engine = new SharedEngine(new LiteDB.Engine.EngineSettings
                { Filename = filename, SharedOneFile = true, Password = args[3] == "-" ? null : args[3] });
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.GetCollection("docs").Update(new BsonDocument { ["_id"] = 1, ["value"] = 1, ["payload"] = new string('x', 1024) });
            }
            finally
            {
                SharedMemoryReaderTable.PublicationStage = null;
                LiteDB.Engine.EngineState.SimulateProcessCrash = null;
            }
            Console.WriteLine("done");
            return true;
        }
        if (mode == "one-file-attach-refused")
        {
            // A writable attach the engine refuses before storage recovery (B1-1-01, B1-10-01).
            var settings = new LiteDB.Engine.EngineSettings
            { Filename = filename, SharedOneFile = true, Password = args[3] == "-" ? null : args[3] };
            if (args[4] == "collation") settings.Collation = new Collation("tr-TR/None");
            else if (args[4] == "cache") settings.CacheSize = -1;
            else if (args[4] == "page-limit") settings.TransactionPageLimit = 0;
            else if (args[4] != "password") throw new ArgumentException(args[4]);
            try
            {
                using var engine = new SharedEngine(settings);
                Console.WriteLine("attached");
            }
            catch (Exception ex) { Console.WriteLine("refused " + ex.GetType().Name + ": " + ex.Message.Replace('\n', ' ')); }
            return true;
        }
        if (mode == "one-file-bootstrap-cut")
        {
            var settings = new LiteDB.Engine.EngineSettings { Filename = filename, SharedMode = true };
            using var admission = NativeAdmission.Open(settings, true);
            // "envelope-b@N": die inside the second envelope copy, after its first N bytes.
            var cut = args[4];
            var prefix = -1;
            if (cut.StartsWith("envelope-b@", StringComparison.Ordinal))
            {
                prefix = int.Parse(cut.Substring("envelope-b@".Length), System.Globalization.CultureInfo.InvariantCulture);
                cut = "envelope-a";
            }
            SharedMemoryMap map = null;
            if (prefix >= 0) SharedMemoryAuthority.MapFile = (file, size) => map = new SharedMemoryMap(file, size);
            var published = false;
            SharedMemoryAuthority.BootstrapStage = stage =>
            {
                if (stage == "envelope-a") published = true;
                // A cut that left B equal to A (A's bytes after the prefix are zero) is a complete
                // copy: the next opener reuses the pair, writes no envelope and passes "envelope-b"
                // only. Die there instead, before its storage validation; reusing a torn B is a bug.
                if (prefix >= 0 && stage == "envelope-b" && !published)
                {
                    var complete = map.Read(SharedMemoryLayout.Page, SharedMemoryLayout.EnvelopeBytes)
                        .SequenceEqual(map.Read(0, SharedMemoryLayout.EnvelopeBytes));
                    Console.WriteLine(complete ? "ready" : "reused-torn-envelope");
                    Console.ReadLine();
                    return;
                }
                if (stage != cut) return;
                if (prefix >= 0)
                    map.Write(SharedMemoryLayout.Page, map.Read(0, SharedMemoryLayout.EnvelopeBytes).Take(prefix).ToArray());
                Console.WriteLine("ready");
                Console.ReadLine();
            };
            using var authority = SharedMemoryAuthority.Open(settings, admission.Identity, () =>
            {
                using var mutex = SharedMutexFactory.Create(SharedMutexNameFactory.Create(filename, settings.SharedMutexNameStrategy));
                try { mutex.WaitOne(); } catch (System.Threading.AbandonedMutexException) { }
                try
                {
                    settings.SharedAdmission = admission;
                    using var core = new LiteDB.Engine.LiteEngine(settings);
                    using var db = new LiteDB.LiteDatabase(core, disposeOnClose: false);
                    if (db.GetCollection("docs").FindById(1)["value"].AsString != "acknowledged") throw new Exception("Lost commit");
                }
                finally { mutex.ReleaseMutex(); }
            });
            return true;
        }
        if (mode != "one-file-lock-hold") return false;
        using var locks = new SharedRangeLocks(filename);
        if (!locks.TryExclusiveDms()) throw new Exception("DMS busy");
        locks.DowngradeDms();
        if (!locks.TryClaim(0)) throw new Exception("Slot busy");
        locks.EnterWrite();
        Console.WriteLine("ready");
        Console.ReadLine();
        Console.WriteLine("done");
        return true;
    }
}
