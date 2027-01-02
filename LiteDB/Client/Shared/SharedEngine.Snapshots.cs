using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;
using LiteDB.Vector;

namespace LiteDB
{
    public partial class SharedEngine
    {
        /// <summary>
        /// Open the read-only snapshot engine for a pure read, or return null when this
        /// file needs the writable operation engine first: a read-only open that fails
        /// (missing or empty file, pending upgrade, index migration or format promotion)
        /// wrote nothing, and an invalid-state header must reach AutoRebuild.
        /// </summary>
        private LiteEngine TryOpenSnapshot(bool recoveredAbandonedOwner)
        {
            // The writable engine repeats a read that failed on damage before it does anything else
            if (this.HasDamagedReads) return null;

            LiteEngine snapshot;
            try
            {
                RebuildRecovery.EnsureAvailable(_settings);
#if NET8_0_OR_GREATER
                this.EnsureReadCoordination();
#endif
                this.AtOwnershipStage("before-snapshot-open");
                snapshot = this.CreateEngine(recoveredAbandonedOwner, this.SnapshotSettings());
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                UninterruptedLock.HandBack(ex);
                return null;
            }
            if (_settings.AutoRebuild && snapshot.InvalidDatafileState)
            {
                snapshot.Dispose();
                return null;
            }
            if (snapshot.ComputedIndexesOutdated && !_settings.ReadOnly && !_settings.ComputedIndexRebuildPostponed)
            {
                // Reading works, but let the writable engine rebuild the computed indexes first.
                snapshot.Dispose();
                return null;
            }
            // A connection that only reads learns the TIMEOUT and CHECKPOINT of the database here.
            this.ObserveHandleTimeout(snapshot.HandleTimeout);
            this.NoteCheckpointPragma(snapshot);
#if DEBUG || TESTING
            this.SnapshotOpens++;
#endif
#if NET8_0_OR_GREATER
            _coordination?.Opened(snapshot.ReadVersion);
#endif
            _recoveryReport = snapshot.RecoveryReport ?? _recoveryReport;
            snapshot.RecoveryReport = _recoveryReport;
            return snapshot;
        }

        private EngineSettings SnapshotSettings()
        {
            var settings = _settings.Clone();
            // A writable connection migrates legacy index ordering on its writable open;
            // only a read-only connection may choose to scan instead.
            settings.LegacyIndexScan = _settings.ReadOnly && _settings.LegacyIndexScan;
            settings.ReadOnly = true;
            settings.Upgrade = false;
            settings.AutoRebuild = false;
            settings.SharedReadSnapshot = true;
            settings.CoordinationSignals = null;
#if NET8_0_OR_GREATER
            if (_readers is SharedMemoryReaders mapped)
            {
                // A process cache must not retain the creating facade through its
                // settings delegates, admission object or cached stream owner.
                settings.SharedReaderVersions = mapped.Table.LiveVersions;
                settings.AutoRebuildAllowed = () => false;
                settings.SharedMaintenance = null;
                settings.SharedAdmission = mapped.Table.Admission;
                settings.SharedFileHandles = null;
            }
#endif
            return settings;
        }

        /// <summary>
        /// Readers streaming under the mutex end with their ownership, like the
        /// operation engine: a later read would no longer be ordered with writers.
        /// </summary>
        private void CloseMutexSnapshotsLocked()
        {
            foreach (var snapshot in _mutexSnapshots) this.CloseRetainedCore(snapshot, checkpoint: false);
            _mutexSnapshots.Clear();
        }

        /// <summary>
        /// Close a snapshot that streamed under the mutex, unless the connection's
        /// Dispose or an exited mutex owner already closed it.
        /// </summary>
        private void CloseMutexSnapshot(LiteEngine snapshot)
        {
            using (UninterruptedLock.Enter(_useLock))
            {
                if (!_mutexSnapshots.Remove(snapshot)) return;
            }
            this.CloseRetainedCore(snapshot);
        }
    }
}
