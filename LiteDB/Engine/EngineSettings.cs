using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// All engine settings used to starts new engine
    /// </summary>
    public partial class EngineSettings
    {
        private int? _transactionPageLimit;
#if DEBUG || TESTING
        internal Action<string> CheckpointStage { get; set; }
        // What each checkpoint attempt of this engine did: "truncated", "partial:<why>",
        // "backfilled:<why>", "refused:<why>", "nothing:<why>" or "unreadable".
        internal Action<string> CheckpointOutcome { get; set; }
        // Replaces the drain deadline of a waiting checkpoint attempt, so a test can decide
        // inside the wait what the readers do without racing the clock.
        internal int? CheckpointDrainMilliseconds { get; set; }
        // Runs before a file-backed WAL is opened only for format inspection.
        internal Action BeforeLogValidationOpen { get; set; }
#endif
        private int _sharedLinger = LiteDB.Client.Shared.SharedProtocolDefaults.LingerMilliseconds;
        /// <summary>Idle retention in milliseconds for qualified one-file Shared connections.
        /// Defaults to 1000; 0 closes synchronously; only a clean participant lingers. Legacy Shared ignores this setting.
        /// Files can remain open after Dispose; use LiteDatabase.ReleaseIdle before deleting them.</summary>
        public int SharedLinger
        {
            get => _sharedLinger;
            set => _sharedLinger = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }
        internal int SharedLingerMilliseconds { get => SharedLinger; set => SharedLinger = value; }
        internal Func<int[]> SharedReaderVersions { get; set; }
        // Consulted only when AutoRebuild is about to rebuild an invalid-state file, while
        // the caller holds the database exclusively; null allows the rebuild.
        internal Func<bool> AutoRebuildAllowed { get; set; }
        // Shared mode: this open's part of the wait for readers of a 5.x log, and why it was refused.
        internal ConversionWait ConversionWait { get; set; }
        // Mapped replacements hold sole-participant authority through installation and rekey.
        internal Func<IDisposable> SharedMaintenance { get; set; }
        // Shared mode: outlives each short-lived engine; rations close checkpoints too.
        internal CheckpointBackoff CheckpointBackoff { get; set; }
        internal bool SharedReadSnapshot { get; set; }
        internal Func<string, string, string[]> SharedReaderFiles { get; set; }
        internal SharedDurabilityState SharedDurability { get; set; }
        // Shared mode on Windows: data/log file handles kept open between operations.
        internal SharedFileHandles SharedFileHandles { get; set; }
        // Shared mode: an operation's engine close checkpoints only once the WAL holds this
        // many pages (at most the CHECKPOINT pragma); the connection's final close always does.
        internal int CloseCheckpointPages { get; set; }

        /// <summary>
        /// Checkpoint after every commit without changing the persisted CHECKPOINT pragma. Used when
        /// the WAL is volatile (a caller's data stream without a log stream). The checkpoint only
        /// backfills versions no open snapshot still needs: while another thread holds a cursor, a
        /// commit reaches the caller's stream at a later commit or at the close checkpoint.
        /// </summary>
        internal bool CheckpointEachCommit { get; set; }

        /// <summary>
        /// A caller's data or log stream cannot be written (set by the engine on its own copy of
        /// the settings). The engine opens writable, as 5.x did, unless the open would have to change a stream
        /// (recovery or repair, trimming a partial page, index migration, format conversion); then
        /// it reads the streams as they are, with <see cref="ReadOnly"/> and
        /// <see cref="LegacyIndexScan"/>, and still accepts explicit transactions that only read.
        /// Without a caller-supplied log stream, writes are rejected: an engine-owned log cannot
        /// retain changes after close when the data stream cannot be checkpointed.
        /// </summary>
        internal bool ReadOnlyStorage { get; set; }

        // Experimental coordinator: set only on the coordinator's own engine.
        internal ICoordinationSignals CoordinationSignals { get; set; }
        // Grouped WAL commits call this only after the covering durable barrier.
        // It is deliberately an action rather than another publication interface so
        // existing signal implementations retain their append/structural contract.
        internal Action<int> DurableCommitPublication { get; set; }
        // Captured by each EngineState so delayed stop cleanup cannot fence a successor.
        internal long SharedWriterTenure { get; set; }
        internal object TransactionOwner { get; set; }
        // The database that a Shared connection opens wait budgets for: the name of its mutex, which every
        // connection to the file shares. Its engine's waits join them (TransactionWaitBudget).
        internal string WaitBudgetKey { get; set; }
        internal bool BypassDirectHost { get; set; }
        internal bool SharedMode { get; set; }
        /// <summary>Called by LiteEngine.Open once credentials, collation and settings are validated,
        /// before WAL restore or any later recovery step; mutations before it are structural scopes.</summary>
        internal Action OpenValidated { get; set; }
        internal LiteDB.Client.Shared.NativeAdmission SharedAdmission { get; set; }
        // Native admission state of a physical-file engine, shown as $database.nativeAdmission.
        // NativeAdmitted: a Direct host or a Shared participant holds native admission.
        // NativeAdmissionOff: why the file is open without it (D-23); null otherwise.
        internal bool NativeAdmitted { get; set; }
        internal string NativeAdmissionOff { get; set; }
        // The rebuild's temporary copy: it takes the database's admission route, but the database already
        // reported it, so it writes no warning of its own.
        internal bool RebuildCandidate { get; set; }

        /// <summary>
        /// How a file database is admitted on storage that cannot hold native admission: network, virtual or
        /// unknown storage is refused by default (<see cref="AdmissionMode.Native"/>).
        /// <see cref="AdmissionMode.UnsafeSharedStorage"/> opens it without cross-process locking, as LiteDB 5 did.
        /// See docs/storage-support.md. (default: Native)
        /// </summary>
        public AdmissionMode Admission
        {
            get
            {
#if TESTING
                if (!_admission.HasValue && TestDefaultAdmission.HasValue) return TestDefaultAdmission.Value;
#endif
                return _admission ?? AdmissionMode.Native;
            }
            set => _admission = value;
        }

        private AdmissionMode? _admission;

#if TESTING
        /// <summary>Test builds only: the admission mode of settings that did not choose one
        /// (LITEDB_TEST_ADMISSION=unsafe-shared-storage), so admission suites can run under the opt-in.</summary>
        internal static AdmissionMode? TestDefaultAdmission =
            Environment.GetEnvironmentVariable("LITEDB_TEST_ADMISSION") == "unsafe-shared-storage" ? AdmissionMode.UnsafeSharedStorage : (AdmissionMode?)null;
#endif

        internal EngineSettings Clone() => (EngineSettings)this.MemberwiseClone();

        /// <summary>Use one-file Shared coordination on qualified platforms by default.
        /// Automatic selection is evaluated when a Shared connection captures these settings.
        /// Set false to use legacy sidecars (removed in v7). Explicit true requires a qualified physical file.</summary>
        public bool SharedOneFile
        {
            get => SharedOneFileOverride ?? (this.SharedMode && LiteDB.Client.Shared.SharedProtocolDefaults.OneFile);
            set => SharedOneFileOverride = value;
        }
        internal bool? SharedOneFileOverride { get; set; }
        // One-file Shared: empty the WAL at a checkpoint although other processes are attached.
        internal bool SharedTruncateWithPeers
        {
            get => SharedTruncateWithPeersOverride ?? LiteDB.Client.Shared.SharedProtocolDefaults.TruncateWithPeers;
            set => SharedTruncateWithPeersOverride = value;
        }
        internal bool? SharedTruncateWithPeersOverride { get; set; }
        /// <summary>Coordination bytes at first initialization; zero derives size from capacities. No live resize.</summary>
        public long SharedMemorySize { get; set; }
        /// <summary>Process capacity chosen by the initializing first opener (default 256).</summary>
        public int SharedProcessCapacity { get; set; } = 256;
        /// <summary>Distinct snapshot generations per process chosen at initialization (default 256).</summary>
        public int SharedGenerationCapacity { get; set; } = 256;

        /// <summary>
        /// Select how documents are written. Auto uses compact writes when
        /// beneficial and lazily promotes existing v11 databases to v12.
        /// </summary>
        public CompactStorageMode CompactStorage { get; set; } = CompactStorageMode.Auto;

        /// <summary>
        /// Memory and transaction defaults for this database. Explicit limits
        /// take precedence regardless of property assignment order.
        /// </summary>
        public MemoryProfile MemoryProfile { get; set; } = MemoryProfile.Balanced;

        /// <summary>
        /// Get/Set custom stream to be used as datafile (can be MemoryStream or TempStream). Do not use FileStream - to use physical file, use "filename" attribute (and keep DataStream/WalStream null)
        /// </summary>
        public Stream DataStream { get; set; } = null;

        /// <summary>
        /// Get/Set custom stream to be used as log file. If is null, use a new TempStream (for TempStream datafile) or MemoryStream (for MemoryStream datafile)
        /// </summary>
        public Stream LogStream { get; set; } = null;

        /// <summary>
        /// Get/Set custom stream to be used as temp file. If is null, will create new FileStreamFactory with "-tmp" on name
        /// </summary>
        public Stream TempStream { get; set; } = null;

        /// <summary>
        /// Full path or relative path from DLL directory. Can use ':temp:' for temp database or ':memory:' for in-memory database. (default: null)
        /// </summary>
        public string Filename { get; set; }

        /// <summary>
        /// Get database password to decrypt pages
        /// </summary>
        public string Password { get; set; }

        /// <summary>
        /// If database is new, initialize with allocated space (in bytes) (default: 0)
        /// </summary>
        public long InitialSize { get; set; } = 0;

        /// <summary>
        /// Optional increased LIMIT_SIZE, in bytes, used only when migrating legacy indexes.
        /// Must be at least the stored limit. Persisted with successful migration; null preserves it.
        /// Allows retrying an incomplete migration whose stored limit is too small.
        /// </summary>
        public long? IndexMigrationLimitSize { get; set; }

        /// <summary>
        /// Soft page-cache target in bytes. Zero selects the storage-specific
        /// default of the selected <see cref="MemoryProfile"/>.
        /// </summary>
        public long CacheSize { get; set; } = 0;

        /// <summary>
        /// Pages retained by one transaction before a cooperative safepoint.
        /// Defaults to the profile threshold; explicit values must be positive.
        /// </summary>
        public int TransactionPageLimit
        {
            get => _transactionPageLimit ?? MemoryProfileDefaults.GetTransactionPageLimit(this.MemoryProfile);
            set => _transactionPageLimit = value;
        }

        /// <summary>
        /// Create database with custom string collection (used only to create database) (default: Collation.Default)
        /// </summary>
        public Collation Collation { get; set; }

        /// <summary>
        /// Indicate that engine will open files in readonly mode (and will not support any database change)
        /// </summary>
        public bool ReadOnly { get; set; } = false;

        /// <summary>
        /// With <see cref="ReadOnly"/>, open a file whose indexes still need the v11 ordering
        /// migration without changing it. Queries ignore those indexes and use full scans,
        /// so results stay correct but lookups become linear. Writable opens always migrate.
        /// Defaults to <see cref="ReadOnly"/>, so a 5.0.21 file opens read-only as before; an explicit
        /// false refuses such a file instead.
        /// </summary>
        public bool LegacyIndexScan
        {
            get => this.LegacyIndexScanOverride ?? this.ReadOnly;
            set => this.LegacyIndexScanOverride = value;
        }

        /// <summary>Null until <see cref="LegacyIndexScan"/> is set; it then follows <see cref="ReadOnly"/>.</summary>
        internal bool? LegacyIndexScanOverride { get; set; }

        /// <summary>
        /// After a Close with exception do a database rebuild on next open
        /// </summary>
        public bool AutoRebuild { get; set; } = false;

        /// <summary>
        /// Rebuild format v7 files before opening, retaining a backup. Writable v8/v9/v10 opens migrate indexes automatically.
        /// </summary>
        public bool Upgrade { get; set; } = false;

        /// <summary>
        /// Reject a document before it is written (insert, update, upsert, bulk) when it contains, at any depth
        /// including <c>_id</c>, a Local or Unspecified <see cref="DateTime"/> that does not exist in
        /// <see cref="TimeZoneInfo.Local"/> (the skipped hour of a daylight-saving transition). Such a value is
        /// otherwise stored as the following valid hour, which can surface as a duplicate key. Throws
        /// <see cref="ArgumentException"/>; inside an explicit transaction the failed operation rolls it back.
        /// The result depends on the time zone of the machine: it never fires on a UTC host, and in zones that
        /// switch at midnight a date-only value can be rejected. Utc, ambiguous, MinValue and MaxValue values are
        /// always accepted; queries are never checked. Prefer storing UTC values. (default: false)
        /// </summary>
        public bool RejectInvalidLocalTime { get; set; } = false;

        /// <summary>
        /// When true, each committed transaction is synced to the storage device (<c>FileStream.Flush(true)</c> on
        /// the log file) before Commit returns, so an acknowledged commit survives power loss and an operating
        /// system crash. This costs about one device sync per commit; transactions that batch many writes and
        /// InsertBulk pay it once. When false (the behaviour before 6.0), committed data is handed to the operating
        /// system only: it survives a crash of the process, but a power loss or operating system crash can lose the
        /// most recent commits. Checksummed WAL recovery discards incomplete transactions and their dependent tail.
        /// Checkpoints and file creation are synced either way.
        /// Not stored in the data file: the same file can be opened with either value. Has no effect on
        /// <c>:memory:</c>, <c>:temp:</c> and non-file streams, which cannot be synced. (default: true)
        /// </summary>
        public bool DurableCommits { get; set; } = true;

        /// <summary>
        /// Device syncs per full checkpoint: 4 (default), 2 or 1. See docs/checkpoint-modes.md.
        /// 2 and 1 are experimental and require <see cref="CheckpointSyncsExperimental"/>.
        /// 4 syncs the WAL, its header recovery copy, the data and the new WAL salt separately.
        /// 2 syncs the WAL with its recovery copy once and the data once; it tolerates the same power-loss
        /// states as 4. 1 syncs only the data, like LiteDB 5.0.21: a process crash is still recovered, but a
        /// power loss or operating system crash during a checkpoint can corrupt the file; it is refused in
        /// Shared mode. Independent of <see cref="DurableCommits"/>. Not stored in the data file: any engine
        /// recovers a file checkpointed in any mode. (default: 4)
        /// </summary>
        public int CheckpointSyncs
        {
            get => _checkpointSyncs ?? 4;
            set => _checkpointSyncs = value;
        }

        // Null until set: only an unset mode follows the test-build default below.
        private int? _checkpointSyncs;

        /// <summary>
        /// Opt in to the experimental checkpoint modes: <see cref="CheckpointSyncs"/> 2 or 1 is refused
        /// without it. Mode 4, the default, needs no opt-in. Not stored in the data file. (default: false)
        /// </summary>
        public bool CheckpointSyncsExperimental { get; set; }

        internal static bool IsCheckpointSyncs(int value) => value == 4 || value == 2 || value == 1;

#if TESTING
        /// <summary>
        /// Test builds only: replaces the default mode 4 with mode 2 for engines that did not choose a mode,
        /// so that existing crash and power-loss suites can run in mode 2 (LITEDB_TEST_CHECKPOINT_SYNCS=2).
        /// Mode 1 is never chosen implicitly, not even by this hook.
        /// </summary>
        internal static int? TestDefaultCheckpointSyncs =
            Environment.GetEnvironmentVariable("LITEDB_TEST_CHECKPOINT_SYNCS") == "2" ? 2 : (int?)null;

        /// <summary>The opt-in for the mode the hook above chooses (LITEDB_TEST_CHECKPOINT_SYNCS_EXPERIMENTAL=true).
        /// Without it that mode is refused like any other, so a job that forgets the opt-in fails instead of running mode 4.</summary>
        internal static bool TestCheckpointSyncsExperimental =
            Environment.GetEnvironmentVariable("LITEDB_TEST_CHECKPOINT_SYNCS_EXPERIMENTAL") == "true";
#endif

        /// <summary>The validated mode a disk service uses.</summary>
        internal int EffectiveCheckpointSyncs()
        {
            if (!IsCheckpointSyncs(this.CheckpointSyncs))
                throw new ArgumentOutOfRangeException(nameof(CheckpointSyncs), this.CheckpointSyncs, "Checkpoint Syncs must be 4, 2 or 1.");
            var mode = this.CheckpointSyncs;
            var experimental = this.CheckpointSyncsExperimental;
#if TESTING
            // The hook replaces only the default, which stays 4 where the experimental modes are refused.
            if (!_checkpointSyncs.HasValue && TestDefaultCheckpointSyncs.HasValue &&
                !LiteDB.Client.Shared.NativeAdmission.WithoutOrderingGuarantee(this.NativeAdmissionOff))
            {
                mode = TestDefaultCheckpointSyncs.Value;
                experimental = TestCheckpointSyncsExperimental;
            }
#endif
            if (mode != 4 && !experimental) throw CheckpointSyncsExperimentalRequired(mode, nameof(CheckpointSyncsExperimental));
            if (mode == 1 && this.SharedMode) throw SharedCheckpointSyncsRefused();
            if (mode != 4 && LiteDB.Client.Shared.NativeAdmission.WithoutOrderingGuarantee(this.NativeAdmissionOff))
                throw UnsafeStorageCheckpointSyncsRefused(mode);
            return mode;
        }

        internal static NotSupportedException UnsafeStorageCheckpointSyncsRefused(int mode) => new NotSupportedException(
            $"Checkpoint Syncs={mode} is not supported on storage opened with Admission=unsafe-shared-storage, or on storage " +
            "that could not be classified: the experimental modes rely on write ordering that network and virtual storage " +
            "does not guarantee. Use 4.");

        /// <summary>The refusal of mode 2 or 1 without the experimental opt-in (D-03).</summary>
        internal static ArgumentException CheckpointSyncsExperimentalRequired(int mode, string parameter) => new ArgumentException(
            $"Checkpoint Syncs={mode} is experimental. Set \"Checkpoint Syncs Experimental=true\" in the connection string " +
            "(EngineSettings.CheckpointSyncsExperimental) to use it: mode 2 keeps the power-loss safety of 4 but is weaker " +
            "against media damage, mode 1 survives only a process crash (docs/checkpoint-modes.md). " +
            "The default, Checkpoint Syncs=4, needs no opt-in.", parameter);

        internal static NotSupportedException SharedCheckpointSyncsRefused() => new NotSupportedException(
            "Checkpoint Syncs=1 is not supported in Shared mode: it would remove the power-loss guarantee of every " +
            "other connection to the file. Use 4 or 2.");

        /// <summary>
        /// Zone used by <see cref="RejectInvalidLocalTime"/>; null means <see cref="TimeZoneInfo.Local"/>.
        /// Internal so tests do not depend on the time zone of the machine.
        /// </summary>
        internal TimeZoneInfo LocalTimeZone { get; set; }

        /// <summary>
        /// Is used to transform a <see cref="BsonValue"/> from the database on read. This can be used to upgrade data from older versions.
        /// </summary>
        public Func<string, BsonValue, BsonValue> ReadTransform { get; set; }
        
        /// <summary>
        /// Determines how the mutex name is generated.
        /// </summary>
        public SharedMutexNameStrategy SharedMutexNameStrategy { get; set; }

        /// <summary>
        /// Create new IStreamFactory for datafile
        /// </summary>
        internal IStreamFactory CreateDataFactory(bool useAesStream = true)
        {
            if (this.DataStream != null)
            {
                return new StreamFactory(this.DataStream, useAesStream ? this.Password : null, false);
            }
            else if (this.Filename == ":memory:")
            {
                return new StreamFactory(new MemoryStream(), this.Password, true);
            }
            else if (this.Filename == ":temp:")
            {
                return new StreamFactory(new TempStream(), this.Password, true);
            }
            else if (!string.IsNullOrEmpty(this.Filename))
            {
                return new FileStreamFactory(this.Filename, this.Password, this.ReadOnly, false, useAesStream,
                    handles: this.SharedFileHandles, mappedShared: this.SharedOneFile && this.SharedMode);
            }

            throw new ArgumentException("EngineSettings must have Filename or DataStream as data source");
        }

        internal long GetCacheSize()
        {
            var defaultSize = MemoryProfileDefaults.GetCacheSize(this.MemoryProfile,
                this.Filename == ":memory:" || this.DataStream is MemoryStream);
            if (this.CacheSize < 0) throw new ArgumentOutOfRangeException(nameof(this.CacheSize));
            if (this.CacheSize > 0) return this.CacheSize;
            return defaultSize;
        }

        /// <summary>
        /// Create new IStreamFactory for logfile
        /// </summary>
        /// <summary>
        /// The one definition of an empty WAL file for Shared mode: its logical length is 0.
        /// The file is absent, zero bytes long, or encrypted and no longer than its preamble
        /// (an emptied encrypted log keeps that page). Reads the directory entry only, except
        /// for a short encrypted file.
        /// </summary>
        internal bool SharedLogIsEmpty()
        {
            try { return this.CreateLogFactory().GetLength() == 0; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
        }

        /// <summary>
        /// The log is in memory (or in a temporary file) and goes with the engine: a stream database without
        /// a log stream, and a memory or temporary one. The data must never depend on it. Matches
        /// <see cref="CreateLogFactory"/>.
        /// </summary>
        internal bool LogIsVolatile => this.LogStream == null &&
            (string.IsNullOrEmpty(this.Filename) || this.Filename == ":memory:" || this.Filename == ":temp:");

        internal IStreamFactory CreateLogFactory()
        {
            if (this.LogStream != null)
            {
                return new StreamFactory(this.LogStream, this.Password, false, isLog: true);
            }
            else if (this.Filename == ":memory:")
            {
                return new StreamFactory(new MemoryStream(), this.Password, true, isLog: true);
            }
            else if (this.Filename == ":temp:")
            {
                return new StreamFactory(new TempStream(), this.Password, true, isLog: true);
            }
            else if (!string.IsNullOrEmpty(this.Filename))
            {
                var logName = FileHelper.GetLogFile(this.Filename);

                var factory = new FileStreamFactory(logName, this.Password, this.ReadOnly, false, isLog: true,
                    handles: this.SharedFileHandles, durableCommits: this.DurableCommits && !this.SharedMode, mappedShared: this.SharedOneFile && this.SharedMode,
                    sharedSidecar: this.SharedMode);
#if DEBUG || TESTING
                factory.BeforeValidationOpen = this.BeforeLogValidationOpen;
#endif
                return factory;
            }

            return new StreamFactory(new MemoryStream(), this.Password, true, isLog: true);
        }

        /// <summary>
        /// Create new IStreamFactory for temporary file (sort)
        /// </summary>
        internal IStreamFactory CreateTempFactory()
        {
            if (this.SharedReadSnapshot)
            {
                return new StreamFactory(new TempStream(), this.Password, true);
            }
            if (this.TempStream != null)
            {
                return new StreamFactory(this.TempStream, this.Password, false);
            }
            else if (this.Filename == ":memory:")
            {
                return new StreamFactory(new MemoryStream(), this.Password, true);
            }
            else if (this.Filename == ":temp:")
            {
                return new StreamFactory(new TempStream(), this.Password, true);
            }
            else if (!string.IsNullOrEmpty(this.Filename))
            {
                var tempName = FileHelper.GetTempFile(this.Filename);

                return new FileStreamFactory(tempName, this.Password, false, true);
            }

            return new StreamFactory(new TempStream(), this.Password, true);
        }
    }
}
