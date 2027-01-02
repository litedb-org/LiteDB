using System;
using System.IO;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        private readonly bool _readOnlyLegacyFallback;

        private static bool ValidateOneFileSettings(EngineSettings settings)
        {
            // Caller streams and temporary databases retain the legacy implementation.
            if (!settings.SharedOneFileOverride.HasValue && !NativeAdmission.IsFile(settings))
                settings.SharedOneFile = false;
            var legacyReadOnly = false;
#if NET8_0_OR_GREATER
            if (!settings.SharedOneFileOverride.HasValue)
            {
                var filename = Path.GetFullPath(settings.Filename);
                legacyReadOnly = (settings.ReadOnly || settings.ReadOnlyStorage) &&
                    SharedOfflineUpgrade.HasLegacyRemnants(filename);
                if (SharedCoordinationPolicy.VolumeFailure(filename) != null || legacyReadOnly)
                    settings.SharedOneFile = false;
            }
#endif
            if (!settings.SharedOneFile) return legacyReadOnly;
#if NET8_0_OR_GREATER
            if (!NativeAdmission.IsFile(settings)) throw new NotSupportedException("SharedOneFile requires a physical database file.");
            if (!SharedMemoryAuthority.IsPlatformQualified)
                throw new PlatformNotSupportedException("ABI-2 Shared requires .NET 8 or later on qualified Linux x64/ARM64, Windows x64 or macOS x64/ARM64; other targets remain disabled pending hosted qualification.");
#else
            throw new PlatformNotSupportedException("SharedOneFile requires .NET 8 or later.");
#endif
            return false;
        }

        // The first native admission. A legacy-family open (one-file off: an explicit override or caller
        // streams) is refused by the mapped family's claim of a process that may only linger: it asks
        // that process to leave and waits for it, bounded (Shared linger exclusive handoff, design 7.4).
        // A one-file open never meets the mapped family's refusal.
        private NativeAdmission OpenAdmission()
        {
#if NET8_0_OR_GREATER
            if (!_settings.SharedOneFile)
                return SharedExclusiveRequest.Run(_settings, _ => NativeAdmission.OpenShared(_settings));
#endif
            // Storage without native admission is refused unless opted in (D-23). There, and on platforms
            // without native locks, OpenShared refuses an explicit one-file request and falls back to legacy
            // (an unlocked admission) for the default selection.
#if NET8_0_OR_GREATER
            return SharedParticipantRegistry.OpenAfterMove(() => NativeAdmission.OpenShared(_settings));
#else
            return NativeAdmission.OpenShared(_settings);
#endif
        }

        // A default read-only open whose mapped authority cannot be created or opened for lack of permission
        // (a directory without create rights, a -shm that this account may not write) reads under the
        // database mutex instead (SharedProtectedReaders), next to participants of either protocol.
        private bool MayReadProtected
        {
            get
            {
#if NET8_0_OR_GREATER
                return !_settings.SharedOneFileOverride.HasValue && _settings.SharedOneFile && (_settings.ReadOnly || _settings.ReadOnlyStorage);
#else
                return false;
#endif
            }
        }

        // Created by an account that may not write the database, -shm would belong to that account, and the
        // accounts that do write could not open it. One that is there already is used or refused as usual.
        private bool WouldLockOutWriters()
        {
#if NET8_0_OR_GREATER
            return !File.Exists(SharedMemoryAuthority.PathFor(_settings.Filename)) && DatabaseFileRights.IsReaderOnly(_settings.Filename);
#else
            return false;
#endif
        }

        // Darwin keeps admission in <directory>/.litedb-admission/<identity>.lock, so in a directory
        // without create rights the default read-only open fails at admission, before the mapped
        // authority (UnauthorizedAccess, or EACCES/EROFS/EPERM from the lock file). It keeps the
        // read-only legacy protocol under the same rules as w1-08-01, plus two Darwin ones:
        // - no ABI-2 authority file exists, so no ABI-2 participant is live (one that is live has
        //   its -shm; a retired or unreadable one also refuses, as the lock file's family claim
        //   cannot be inspected);
        // - the data file has no write bits, or its volume is mounted read-only (DatabaseFileLock's
        //   existing Darwin read-only rule): that fences writers, so the data-inode read lock
        //   replaces the lock file.
        // Otherwise the original permission error is raised.
        private bool CanFallBackToLegacyReadOnlyAdmission(Exception error)
        {
#if NET8_0_OR_GREATER
            return System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX) &&
                !_settings.SharedOneFileOverride.HasValue && _settings.SharedOneFile && _admission == null &&
                _settings.ReadOnly && !_settings.Upgrade && DatabaseLockFile.IsPermissionFailure(error) &&
                !File.Exists(SharedMemoryAuthority.PathFor(_settings.Filename));
#else
            return false;
#endif
        }

#if (DEBUG || TESTING) && NET8_0_OR_GREATER
        internal SharedMemoryReaderTable MappedReaderTable => (_readers as SharedMemoryReaders)?.Table;
#endif
#if (DEBUG || TESTING) && NET8_0_OR_GREATER
        private Action<string> HandoffPublication;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private void CaptureHandoffPublication()
        {
#if (DEBUG || TESTING) && NET8_0_OR_GREATER
            HandoffPublication = SharedMemoryReaderTable.PublicationStage;
#endif
        }

        // A retained writable core protects a fresh committed snapshot while
        // the usual read cache is installed, without ending its writer tenure.
        private IBsonDataReader TryQueryRetained(string collection, Query query)
        {
            var retained = _pin;
            if (retained == null || !this.TryEnterPin(retained)) return null;
            var transferred = false;
            Exception failure = null;
            try
            {
                if (_engine.HasActiveTransaction) return null;
                var snapshot = this.TryOpenSnapshot(false);
                if (snapshot == null) return null;
                transferred = true;
                return this.QuerySnapshot(collection, query, snapshot, retained);
            }
            catch (Exception error) when (error.Note(out failure)) { throw; }
            finally
            {
                try { if (!transferred) this.CloseDatabase(retained); }
                catch (Exception cleanup) when (failure != null) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
            }
        }

        private void ReleaseSnapshotUse(SharedMutexPin use)
        {
            if (use != null) this.CloseDatabase(use);
            else _owner.Exit();
        }

        private bool UsesMappedTenure => _settings.SharedOneFile && !_settings.ReadOnly && !_settings.ReadOnlyStorage;

        private SharedMutexPin AcquirePin()
        {
#if NET8_0_OR_GREATER
            if (this.UsesMappedTenure)
            {
                var table = (_readers as SharedMemoryReaders)?.Table;
                if (table == null) throw new ObjectDisposedException(nameof(SharedEngine));
                // A writable connection of a participant opened read-only is about to take the writer.
                table.WithdrawReadOnlyAccess();
                using (table.RequestWriter(this.IsDisposed))
                {
                    if (System.Threading.Volatile.Read(ref _disposed) != 0)
                        throw new ObjectDisposedException(nameof(SharedEngine));
                    return SharedMutexPin.AcquireTenure(_mutex, _turnstile, this.WeakPinWaiters(), this.WeakPinClose(),
                        new SharedWriterTenure(table), this.PinIdleLimit, this.WeakPinCancelled());
                }
            }
#endif
            using (this.RequestMappedTurn())
                return SharedMutexPin.Acquire(_mutex, _turnstile, this.WeakPinWaiters(), this.WeakPinClose(), this.PinIdleLimit, this.PinHoldLimit, this.WeakPinCancelled());
        }

        private bool IsDisposed() => System.Threading.Volatile.Read(ref _disposed) != 0;

        private IDisposable RequestMappedTurn()
        {
#if NET8_0_OR_GREATER
            if (!(_readers is SharedMemoryReaders mapped)) return null;
            var table = mapped.Table;
            if (table == null) throw new ObjectDisposedException(nameof(SharedEngine));
            return table.RequestWriter(this.IsDisposed);
#else
            return null;
#endif
        }

        private static void BindParticipantSettings(EngineSettings settings, ISharedReaderRegistry readers)
        {
#if NET8_0_OR_GREATER
            if (readers is SharedMemoryReaders mapped)
            {
                settings.TransactionOwner = mapped.Table.LocalTransactions.Token;
                settings.SharedMaintenance = () => mapped.Table.Maintain(settings);
                settings.CheckpointBackoff = mapped.Table.Settings.CheckpointBackoff;
                settings.SharedDurability = mapped.Table.Settings.SharedDurability;
                settings.CoordinationSignals = mapped.Table;
                settings.DurableCommitPublication = mapped.Table.PublishDurableCommit;
            }
#endif
        }

        private static ISharedReaderRegistry CreateReaderRegistry(EngineSettings settings)
        {
            if (!settings.SharedOneFile) return new SharedReaderRegistry(settings.Filename, settings.SharedReaderFiles);
#if NET8_0_OR_GREATER
            if (!NativeAdmission.IsFile(settings)) throw new NotSupportedException("SharedOneFile requires a physical database file.");
            return SharedParticipantRegistry.Attach(settings);
#else
            throw new PlatformNotSupportedException("SharedOneFile requires .NET 8 or later.");
#endif
        }
    }
}
