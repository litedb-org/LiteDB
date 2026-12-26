using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        private const int HR_ERROR_INVALID_FUNCTION = unchecked((int)0x80070001);
        private const int HR_ERROR_NOT_SUPPORTED = unchecked((int)0x80070032);
        private const int ERRNO_EINVAL = 22;
        private const int ERRNO_EROFS = 30;
        private const int ERRNO_ENOTSUP_BSD = 45;
        private const int ERRNO_ENOTSUP_LINUX = 95;

        private readonly bool _durableCommits;
        private readonly int _checkpointSyncs;

        /// <summary>Configured device syncs per full checkpoint: 4, 2 or 1 (docs/checkpoint-modes.md).</summary>
        internal int CheckpointSyncs => _checkpointSyncs;

        /// <summary>
        /// The syncs a checkpoint uses. Only a full checkpoint of a checksummed WAL without retirement
        /// witnesses or an outstanding header journal can publish the next salt with its data; every
        /// other checkpoint keeps the four-sync protocol. So does a WAL that recovery replayed as the
        /// previous chain: its successor salt is already the header's (docs/checkpoint-modes.md).
        /// </summary>
        internal int CheckpointSyncsFor(bool full, WalRetirement retirement)
        {
            if (_checkpointSyncs == 4 || !full || !ChecksumsEnabled || retirement != null || _checksums.Retirement.Root != 0 ||
                _checksums.JournalBytes != 0 || _checksums.Sequence > uint.MaxValue) return 4;
            // Another Shared process may have published a salt and redo sequence since this engine
            // opened (a full checkpoint whose WAL reset was refused): stamp what the file holds.
            var header = new byte[PAGE_SIZE];
            var data = _dataPool.Writer.Value;
            using (UninterruptedLock.Enter(data))
            {
                data.Position = 0;
                data.ReadRequired(header, 0, header.Length);
            }
            var page = new BufferSlice(header, 0, PAGE_SIZE);
            PageChecksum.Validate(page, 0);
            _checksums.Publish(WalGeneration.HeaderSalt(page), WalGeneration.RedoSequence(page));
            // A durable copy flag (an interrupted copy that recovery did not rewrite) would become the
            // footer's header copy, identical to this copy's first page-0 write: damaged redo next to a
            // started copy could then pass as an incomplete barrier. Four syncs stamp and clear it.
            if (header[WalGeneration.CopyFlagPosition] != 0) return 4;
            return WalGeneration.Equal(_checksums.Salt, _checksums.HeaderSalt) ? _checkpointSyncs : 4;
        }
        private readonly SharedDurabilityState _sharedDurability;
        private volatile bool _logFlushDegraded;

        // Set by this engine's first successful log device sync. That sync also makes
        // blank slots found at open durable, even if an earlier engine cleared them on
        // storage that could not sync, so reclaimed slots are reused only after it
        // (see ProveLogSync).
        private volatile bool _logSyncProven;

        // A device sync of the log, or of the data header that nothing else can restore, failed: what no earlier sync covered may be lost, also when a later one succeeds.
        private volatile Exception _logSyncFailure;

        // Syncs of the log or its name that are running, of the log's writer and of the commit group.
        private int _logSyncsRunning;

        // Commits that ended without a proven sync are numbered: the caller opted out, the storage cannot sync, or
        // the log goes with the engine. A later sync of the log, or a whole checkpoint, saves all up to a number.
        private long _unsavedCommits;
        private long _savedCommits;

        /// <summary>The WAL's name is not known to be durable yet, and its storage may still sync it.</summary>
        private bool LogDirectorySyncPending => !_logDirectorySynced && !_logFlushDegraded && !_logDirectoryUnsyncable;

        /// <summary>
        /// Refuse to build on the log after a device sync of it failed, also before that failure is recorded and
        /// stops the engine. A sync by the log's writer is noted before that writer is released.
        /// </summary>
        internal void RequireNoLogSyncFailure()
        {
            var failure = _logSyncFailure;
            if (failure == null) return;
            // The thread that got it records it only after it has the writer.
            this.RecordWriteFailure("A device sync", WriteFailure.InFile(failure, FileOrigin.Log));
            this.RequireNoWriteFailure();
        }

        internal bool LogSyncFailed => _logSyncFailure != null;

        // The storage of the log answered a sync with "read-only", although the engine had just written to it.
        private volatile bool _logTurnedReadOnly;

        /// <summary>A commit without a proven sync can be gone, not only from the device but from the system's cache.</summary>
        internal bool LogContentUncertain => this.LogSyncFailed || _logTurnedReadOnly;

        /// <summary>
        /// Nothing saved this commit yet (<see cref="TransactionPages.UnsavedCommit"/>). One without a number was synced.
        /// </summary>
        internal bool MayBeLost(long commit) => commit > Volatile.Read(ref _savedCommits);

        /// <summary>The number of a commit, or of several that ended together, without a proven sync. Caller holds the log writer lock.</summary>
        internal long NumberUnsavedCommit() => Interlocked.Increment(ref _unsavedCommits);

        /// <summary>Everything in the log is on the device, or in the data file. Caller holds the log writer lock.</summary>
        internal void CommitsSaved() => Volatile.Write(ref _savedCommits, Volatile.Read(ref _unsavedCommits));

        // Set once this engine made the WAL's directory entry durable. Until then a durable
        // commit is not acknowledged: syncing a new WAL does not persist its name on Unix.
        // A caller's stream has no name to sync.
        private volatile bool _logDirectorySynced;

        // The WAL's directory answered "cannot sync" (#2242): its name is not claimed durable.
        private volatile bool _logDirectoryUnsyncable;

        /// <summary>
        /// False when commits reach the OS cache only: the caller opted out
        /// (<see cref="EngineSettings.DurableCommits"/>), the log storage rejected a durable
        /// flush or its directory sync, or the log's syncs cannot report failures.
        /// </summary>
        internal bool IsLogFlushDurable => _durableCommits && !_logFlushDegraded && !_logDirectoryUnsyncable &&
            !this.LogSyncUnverified && !(_sharedDurability?.Degraded ?? false);

        /// <summary>
        /// This engine fenced the mapped publication for an opted-out commit. Only the core that
        /// wrote those commits repairs their fence: another core of the same tenure has not seen
        /// them and would publish an older version. It stays set after a repair: it only says that
        /// this core may repair; the writer's fence serial decides whether a repair publishes.
        /// </summary>
        internal volatile bool OptedOutFence;

        /// <summary>
        /// Commits reach the OS cache only because the caller opted out
        /// (<see cref="EngineSettings.DurableCommits"/> = false): the log would otherwise flush
        /// durably and verifiably. Any degraded or unverifiable sync makes this false.
        /// </summary>
        internal bool OnlyOptedOut => !_durableCommits && !_logFlushDegraded && !_logDirectoryUnsyncable &&
            !this.LogSyncUnverified && !(_sharedDurability?.Degraded ?? false);

        /// <summary>
        /// Make the opted-out commits in the WAL durable before the writer repairs their fence
        /// (Q1): sync the WAL and, once per engine, its directory entry, as the protected opener's
        /// <see cref="SyncSharedRecovery"/> does. True only when both syncs verifiably succeeded
        /// and nothing degraded; false leaves the fence to the next protected opener. A failed
        /// sync throws, and the caller stops: no later write may build on it.
        /// </summary>
        internal bool SyncOptedOutLog()
        {
            // A disposing engine passes: its close repairs before the close checkpoint writes.
            _state.ThrowIfStopped();
            this.RequireNoWriteFailure();
            if (!this.OnlyOptedOut || this.GetFileLength(FileOrigin.Log) == 0) return false;
            var stream = this.WalWriter;
            using (UninterruptedLock.Enter(stream))
            {
                this.RequireNoWriteFailure();
                this.CrashPoint("opt-out-repair-before-sync");
                this.FlushLogToDisk(stream);
                return _logSyncProven && _logDirectorySynced && this.OnlyOptedOut;
            }
        }

        /// <summary>
        /// A file WAL synced through the runtime's Flush(true) (no C library bound on Unix): the
        /// sync is still attempted, but a failure would go unreported, so it never proves
        /// durability. Such a log is not used for slot reuse (see <see cref="ProveLogSync"/>).
        /// </summary>
        private bool LogSyncUnverified => ((ChecksummedWalFactory)_logFactory).IsFile && NativeFileSync.UsesRuntimeSync;

        /// <summary>
        /// Flush a confirmed WAL batch: to the device, or to the OS cache only when the caller opted out.
        /// Caller holds the log writer lock.
        /// </summary>
        private void FlushConfirmedLog(Stream stream, TransactionPages transaction)
        {
            if (_durableCommits) this.FlushLogToDisk(stream);
            else stream.Flush();
            if (transaction != null && (!_durableCommits || _logFlushDegraded || this.LogSyncUnverified || this.LogIsVolatile))
                transaction.UnsavedCommit = this.NumberUnsavedCommit();
        }

        /// <summary>
        /// Opted-out or recovered commits may still reside in the OS cache when checkpoint starts.
        /// Sync the log first, so that a power loss during the checkpoint can still be redone from it.
        /// Caller holds the exclusive database lock.
        /// </summary>
        internal void SyncLogBeforeCheckpoint(uint? verifiedBody = null, int barriers = 4)
        {
            if (_readOnly) return;

            var stream = this.WalWriter;

            using (UninterruptedLock.Enter(stream))
            {
                this.RequireNoWriteFailure();
                // Sync both the header recovery copy and preceding WAL before
                // overwriting data. A failed sync stops checkpoint before any data
                // overwrite; storage that cannot sync at all proceeds degraded (#2242).
                this.PrepareCheckpointHeader(verifiedBody, barriers);
                // A commit group syncs beside this and may have got the failure: a stop waits for this writer.
                this.RequireNoLogSyncFailure();
            }
        }

        /// <summary>
        /// Durably flush the log. Storage that cannot sync at all (some network shares and
        /// virtual file systems, #2242) is downgraded once to an OS-cache flush for the engine lifetime.
        /// Any other failure propagates: the caller must treat the commit outcome as unknown.
        /// Caller holds the log writer lock.
        /// </summary>
        private void FlushLogToDisk(Stream stream)
        {
            if (_logFlushDegraded)
            {
                stream.Flush();
                return;
            }

            this.SyncLogBarrier(stream);
            // The WAL may have been created (or recreated after a checkpoint deleted it) by
            // this or a crashed engine: make its name durable before a commit depends on it.
            if (!_logDirectorySynced) this.SyncLogName();
        }

        /// <summary>
        /// Sync the log at a recovery barrier: checkpoint and header-marker journals, WAL tail
        /// repair and checksum conversion. A real sync is always attempted, even after commits
        /// degraded, so storage that recovers regains its power-loss guarantee. Storage that
        /// answers "cannot sync" (#2242) degrades like commits do: the ordered writes still
        /// reach the OS cache, which keeps the file consistent after a process crash, but
        /// power-loss safety is not claimed (the behaviour before #2818). Any other failure
        /// propagates, so the caller stops before overwriting data. After a failed sync none is tried again.
        /// </summary>
        private void SyncLogBarrier(Stream log)
        {
            this.RequireNoLogSyncFailure();
            this.SyncCreatedHeader();
            this.FlushLogBuffer(log);
            var synced = false;
            Interlocked.Increment(ref _logSyncsRunning);
            try
            {
                log.FlushToDisk();
                synced = true;
            }
            catch (Exception ex) when (this.RefusesLogSync(ex))
            {
                // The pages were written successfully; only the sync request was refused.
                log.Flush();
                this.MarkLogFlushDegraded(ex);
            }
            catch (Exception ex)
            {
                this.NoteLogSyncFailure(ex);
                this.RewriteUnsyncedLog();
                throw;
            }
            finally { Interlocked.Decrement(ref _logSyncsRunning); }
            // A grouped sync beside this one may have got the failure: this success then proves nothing.
            this.RequireNoFailureBesideSync();
            if (!synced) return;
            this.LogSynced();
            if (!this.LogSyncUnverified) _logSyncProven = true;
            if (this.LogDirectorySyncPending) return;
            if (!this.LogSyncUnverified && !this.LogIsVolatile) this.CommitsSaved();
            // Also the commits whose own sync is still to come, whatever fails after this.
            Volatile.Read(ref _commitGroup)?.LogSynced();
        }

        /// <summary>
        /// Before a device sync: write what the log file's stream still buffers, for example padding. When that
        /// fails, on a full disk, no sync was tried, so nothing before it is lost. A caller's stream has one
        /// operation for both.
        /// </summary>
        private void FlushLogBuffer(Stream log)
        {
            if (!((ChecksummedWalFactory)_logFactory).IsFile) return;
            log.Flush();
            this.CrashPoint("log-after-buffer-flush");
        }

        /// <summary>
        /// A sync of the log just succeeded, and no other one ran beside it or failed before. The system reports
        /// lost writes only once, but to nobody else here: a sync that fails later says nothing about this one.
        /// </summary>
        private bool LogSyncStandsAlone => Volatile.Read(ref _logSyncsRunning) == 0 && _logSyncFailure == null;

        /// <summary>For an exception filter: remember the failed sync and let its failure pass.</summary>
        private bool NoteLogSyncFailure(Exception error)
        {
            Interlocked.CompareExchange(ref _logSyncFailure, error, null);
            return false;
        }

        /// <summary>
        /// Before this engine first reuses a slot found blank at open, prove that the log can
        /// sync. The sync also makes clears an earlier engine wrote without one durable. It
        /// targets the raw log, so it adds no padding between a transaction's frames. Storage
        /// that answers "cannot sync" (#2242) degrades, and the caller appends instead; that
        /// engine's commits then skip their own rejected sync, so the probe costs nothing extra.
        /// Caller holds the log writer lock.
        /// </summary>
        private bool ProveLogSync()
        {
            if (_logSyncProven) return true;
            this.RequireNoLogSyncFailure();
            // An unverifiable sync proves nothing, and retrying it per allocation would only cost.
            if (_logFlushDegraded || this.LogSyncUnverified) return false;
            var stream = this.WalWriter;
            var raw = stream is ChecksummedWalStream wal ? wal.RawStream : stream;
            this.SyncCreatedHeader();
            this.FlushLogBuffer(raw);
            Interlocked.Increment(ref _logSyncsRunning);
            try { raw.FlushToDisk(); }
            catch (Exception ex) when (this.RefusesLogSync(ex))
            {
                raw.Flush();
                this.MarkLogFlushDegraded(ex);
                return false;
            }
            catch (Exception ex)
            {
                this.NoteLogSyncFailure(ex);
                this.RewriteUnsyncedLog();
                throw;
            }
            finally { Interlocked.Decrement(ref _logSyncsRunning); }
            this.RequireNoFailureBesideSync();
            this.LogSynced();
            _logSyncProven = true;
            return true;
        }

        /// <summary>
        /// The log's storage cannot sync (#2242). Not when it answers "read-only" after a sync that succeeded: then an
        /// error made the system stop writing to it, and what it had not written is lost, as after a failed sync.
        /// </summary>
        private bool RefusesLogSync(Exception ex)
        {
            if (!IsDurableFlushUnsupported(ex)) return false;
            if (!IsReadOnlyStorage(ex)) return true;
            _logTurnedReadOnly = true;
            return !_logSyncProven;
        }

        private static bool IsReadOnlyStorage(Exception ex) => ex is FileSyncException sync
            ? sync.Errno == ERRNO_EROFS
            : ex.HResult == ERRNO_EROFS && !RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        private void MarkLogFlushDegraded(Exception ex)
        {
            if (_sharedDurability != null) _sharedDurability.Degraded = true;
            if (_logFlushDegraded) return;
            _logFlushDegraded = true;
            LOG($"log storage rejected durable flush ({ex.GetType().Name} 0x{ex.HResult:X8}); commits now flush to the OS cache only", "DISK");
        }

        /// <summary>
        /// After <see cref="SyncLogBarrier"/>, still in the same hold of the log writer lock: make the log's name
        /// durable too, which completes the sync of every commit in it.
        /// </summary>
        private void SyncLogName()
        {
            if (!this.LogDirectorySyncPending) return;
            this.SyncLogDirectory();
            this.RequireNoFailureBesideSync();
            if (!this.LogSyncUnverified && !this.LogIsVolatile) this.CommitsSaved();
            Volatile.Read(ref _commitGroup)?.LogSynced();
        }

        /// <summary>
        /// Sync the WAL directory entry unless the log storage already refused to sync:
        /// then no power-loss guarantee is claimed and the directory sync adds nothing.
        /// A directory that answers "cannot sync" (#2242) is reported through
        /// <see cref="IsLogFlushDurable"/>; file syncs continue. Any other failure propagates,
        /// so a commit fails and an overwrite does not start.
        /// </summary>
        private void SyncLogDirectory()
        {
            // An engine never deletes its WAL while open, and the WAL existed at the sync that
            // set the flag: its name is already durable.
            if (!this.LogDirectorySyncPending) return;
            Interlocked.Increment(ref _logSyncsRunning);
            try
            {
                ((ChecksummedWalFactory)_logFactory).SyncDirectory();
                _logDirectorySynced = true;
            }
            catch (Exception ex) when (this.RefusesLogSync(ex))
            {
                _logDirectoryUnsyncable = true;
                if (_sharedDurability != null) _sharedDurability.Degraded = true;
                LOG($"log directory rejected a durable sync ({ex.GetType().Name} 0x{ex.HResult:X8}); a new WAL's name is not claimed durable", "DISK");
            }
            // Without its name, the log is lost with everything in it.
            catch (Exception ex) when (this.NoteLogSyncFailure(ex)) { throw; }
            finally { Interlocked.Decrement(ref _logSyncsRunning); }
        }

        /// <summary>
        /// True only for answers that mean "this handle cannot be synced", never for a failed sync.
        /// FlushFileBuffers: ERROR_ACCESS_DENIED (on a handle that was just written), ERROR_INVALID_FUNCTION,
        /// ERROR_NOT_SUPPORTED. fsync/F_FULLFSYNC: EINVAL, ENOTSUP/EOPNOTSUPP, EROFS, reported by
        /// <see cref="NativeFileSync"/> for file handles (released .NET runtimes lose Unix sync errors)
        /// and as a raw-errno HResult by other Unix streams.
        /// </summary>
        private static bool IsDurableFlushUnsupported(Exception ex)
        {
            // Unix file handles are synced natively and report the raw errno.
            if (ex is FileSyncException sync) return sync.IsUnsupported;
            if (ex is UnauthorizedAccessException) return true;
            if (!(ex is IOException)) return false;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return ex.HResult == HR_ERROR_INVALID_FUNCTION || ex.HResult == HR_ERROR_NOT_SUPPORTED;
            }

            return ex.HResult == ERRNO_EINVAL || ex.HResult == ERRNO_EROFS ||
                ex.HResult == ERRNO_ENOTSUP_BSD || ex.HResult == ERRNO_ENOTSUP_LINUX;
        }
    }
}
