using System;
using System.IO;

namespace LiteDB.Engine
{
    public partial class EngineSettings
    {
        /// <summary>
        /// Shared linger connection reuse (design v2.3 section 6.3): the settings a Shared
        /// connection was constructed from, compared field by field with a later opener's. Null
        /// when the settings cannot be fingerprinted: a caller delegate, stream or resource is set,
        /// or the filename has no full path. The password is compared in memory.
        /// </summary>
        /// <remarks>
        /// Every instance property of <see cref="EngineSettings"/> is in exactly one of
        /// <see cref="FingerprintCompared"/>, <see cref="FingerprintRefusedWhenSet"/> and
        /// <see cref="FingerprintDerived"/>; a reflection test enforces that, and that changing
        /// any compared property changes the fingerprint.
        /// </remarks>
        internal EngineSettingsFingerprint LingerFingerprint()
        {
            // A caller delegate, stream or resource: its identity is not a value to compare.
            if (this.ReadTransform != null || this.DataStream != null || this.LogStream != null || this.TempStream != null ||
                this.SharedReaderVersions != null || this.AutoRebuildAllowed != null || this.SharedMaintenance != null ||
                this.CheckpointBackoff != null || this.SharedReaderFiles != null || this.SharedDurability != null ||
                this.SharedFileHandles != null || this.CoordinationSignals != null || this.DurableCommitPublication != null ||
                this.TransactionOwner != null || this.OpenValidated != null || this.SharedAdmission != null ||
                this.ConversionWait != null) return null;
#if DEBUG || TESTING
            if (this.CheckpointStage != null || this.CheckpointOutcome != null || this.BeforeLogValidationOpen != null) return null;
#endif
            if (string.IsNullOrEmpty(this.Filename) || this.Filename == ":memory:" || this.Filename == ":temp:") return null;
            string path;
            // The canonical path (symlinks resolved, the volume's own case), the key of the participant registry:
            // every spelling of one file has the same fingerprint and reuses the parked connection (S8).
            // A path that cannot be canonicalized (a dangling link, no access) is not reused.
            try
            {
#if NET8_0_OR_GREATER
                path = LiteDB.Client.Shared.DatabaseFileIdentity.CanonicalPath(this.Filename);
#else
                path = Path.GetFullPath(this.Filename);
#endif
            }
            catch (Exception) { return null; }
            return new EngineSettingsFingerprint(this.LingerValues(path, engineManaged: true));
        }

        /// <summary>
        /// The fingerprinted values of a connection's own settings as they are now, without the fields its
        /// engine manages itself (writer tenure, Shared mode). A Shared connection records them when it is
        /// constructed and parks only while they are unchanged: a rebuild that rekeys the file or changes its
        /// collation updates the connection's settings in place, after the lease's fingerprint was taken.
        /// </summary>
        internal EngineSettingsFingerprint ConnectionValues() =>
            new EngineSettingsFingerprint(this.LingerValues(this.Filename, engineManaged: false));

        private object[] LingerValues(string path, bool engineManaged)
        {
            return new object[]
            {
                path,
                this.Password,
                this.InitialSize,
                this.IndexMigrationLimitSize,
                this.CacheSize,
                _transactionPageLimit,
                this.TransactionPageLimit,
                this.MemoryProfile,
                this.CompactStorage,
                this.Collation?.ToString(),
                this.ReadOnly,
                this.ReadOnlyStorage,
                this.LegacyIndexScan,
                this.AutoRebuild,
                this.Upgrade,
                this.RejectInvalidLocalTime,
                this.DurableCommits,
                this.CheckpointSyncs,
                this.CheckpointSyncsExperimental,
                this.LocalTimeZone,
                this.SharedMutexNameStrategy,
                this.SharedLinger,
                this.SharedOneFileOverride,
                // As a Shared connection evaluates it (it sets SharedMode): a process-wide default that
                // changed since the connection was parked must not be reused.
                this.SharedOneFileOverride ?? LiteDB.Client.Shared.SharedProtocolDefaults.OneFile,
                this.SharedTruncateWithPeersOverride,
                this.SharedTruncateWithPeers,
                this.SharedMemorySize,
                this.SharedProcessCapacity,
                this.SharedGenerationCapacity,
                this.SharedReadSnapshot,
                this.CloseCheckpointPages,
                this.CheckpointEachCommit,
                engineManaged ? (object)this.SharedWriterTenure : null,
                this.BypassDirectHost,
                engineManaged ? (object)this.SharedMode : null,
                // Engine-written native admission state (D-23): never set on a caller's settings, but a
                // connection is only matched under the same admission state.
                this.NativeAdmitted,
                this.NativeAdmissionOff,
                this.RebuildCandidate,
                this.ExistingFileOnly,
#if DEBUG || TESTING
                this.CheckpointDrainMilliseconds,
#endif
            };
        }

        /// <summary>Properties whose values the fingerprint compares (Filename as its canonical path).</summary>
        internal static readonly string[] FingerprintCompared =
        {
            nameof(Filename), nameof(Password), nameof(InitialSize), nameof(IndexMigrationLimitSize), nameof(CacheSize),
            nameof(TransactionPageLimit), nameof(MemoryProfile), nameof(CompactStorage), nameof(Collation), nameof(ReadOnly),
            nameof(ReadOnlyStorage), nameof(LegacyIndexScan), nameof(AutoRebuild), nameof(Upgrade), nameof(RejectInvalidLocalTime),
            nameof(DurableCommits), nameof(CheckpointSyncs), nameof(CheckpointSyncsExperimental), nameof(LocalTimeZone), nameof(SharedMutexNameStrategy), nameof(SharedLinger),
            nameof(SharedOneFileOverride), nameof(SharedOneFile), nameof(SharedTruncateWithPeersOverride), nameof(SharedTruncateWithPeers),
            nameof(SharedMemorySize), nameof(SharedProcessCapacity), nameof(SharedGenerationCapacity), nameof(SharedReadSnapshot),
            nameof(CloseCheckpointPages), nameof(CheckpointEachCommit), nameof(SharedWriterTenure), nameof(BypassDirectHost), nameof(SharedMode),
            nameof(NativeAdmitted), nameof(NativeAdmissionOff), nameof(RebuildCandidate), nameof(ExistingFileOnly),
#if DEBUG || TESTING
            nameof(CheckpointDrainMilliseconds),
#endif
        };

        /// <summary>Properties that hold a caller delegate, stream or resource: any non-null value means no fingerprint.</summary>
        internal static readonly string[] FingerprintRefusedWhenSet =
        {
            nameof(ReadTransform), nameof(DataStream), nameof(LogStream), nameof(TempStream), nameof(SharedReaderVersions),
            nameof(AutoRebuildAllowed), nameof(SharedMaintenance), nameof(CheckpointBackoff), nameof(SharedReaderFiles),
            nameof(SharedDurability), nameof(SharedFileHandles), nameof(CoordinationSignals), nameof(DurableCommitPublication),
            nameof(TransactionOwner), nameof(OpenValidated), nameof(SharedAdmission), nameof(ConversionWait),
#if DEBUG || TESTING
            nameof(CheckpointStage), nameof(CheckpointOutcome), nameof(BeforeLogValidationOpen),
#endif
        };

        /// <summary>Properties that only expose another compared property.</summary>
        internal static readonly string[] FingerprintDerived =
        {
            // What LegacyIndexScan was set to; the compared property is the effective value.
            nameof(LegacyIndexScanOverride),
            // LogStream and Filename.
            nameof(LogIsVolatile),
            // Made from the filename and the mutex name strategy.
            nameof(WaitBudgetKey),
            // The same field as SharedLinger.
            nameof(SharedLingerMilliseconds),
            // The requested admission mode acts only through NativeAdmissionOff: on native storage the opt-in
            // changes nothing, and elsewhere a default opener is refused before it could reuse anything (D-28b).
            nameof(Admission),
            // What this connection found out about the file; no caller sets it.
            nameof(ComputedIndexRebuildPostponed),
        };
    }

    /// <summary>A value of <see cref="EngineSettings.LingerFingerprint"/>; equal when every compared field is equal.</summary>
    internal sealed class EngineSettingsFingerprint : IEquatable<EngineSettingsFingerprint>
    {
        private readonly object[] _values;

        internal EngineSettingsFingerprint(object[] values) { _values = values; }

        /// <summary>The compared filename: the canonical path for a connection's own fingerprint.</summary>
        internal string Path => _values[0] as string;

        public bool Equals(EngineSettingsFingerprint other)
        {
            if (other == null || other._values.Length != _values.Length) return false;
            for (var i = 0; i < _values.Length; i++)
                if (!object.Equals(_values[i], other._values[i])) return false;
            return true;
        }

        public override bool Equals(object obj) => this.Equals(obj as EngineSettingsFingerprint);

        // Never hashed: compared only against the one parked connection of a participant.
        public override int GetHashCode() => _values.Length;
    }
}
