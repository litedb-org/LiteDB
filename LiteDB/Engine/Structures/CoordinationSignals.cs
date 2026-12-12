namespace LiteDB.Engine
{
    /// <summary>Writable admission and terminal fencing for an owned mapped tenure.</summary>
    internal interface IWriteAdmissionSignals : IBatchedCoordinationSignals
    {
        void ValidateWrite();
        void FenceUncertain();
        void Stopped(long tenure);
        void BindState(EngineState state, long tenure);
        /// <summary>Try to exclude every process for WAL truncation; null keeps the WAL.</summary>
        System.IDisposable TryEnterTruncate();
        /// <summary>
        /// A checkpoint may empty the WAL while other processes are attached: no reader lease of
        /// any process under the structural fence is enough, without <see cref="TryEnterTruncate"/>.
        /// </summary>
        bool TruncateWithPeers { get; }
        /// <summary>
        /// Try, without waiting, to keep processes from attaching or leaving while the WAL is
        /// emptied; null leaves the WAL. Held only around the steps that remove WAL data.
        /// </summary>
        System.IDisposable TryEnterReset();
        /// <summary>
        /// The reader leases of every process, scanned only while this writer's structural fence is
        /// open: the scan that may decide to empty the WAL next to attached processes. Null when the
        /// fence is not open at the scan (a reader could then publish a lease right after it) or the
        /// leases cannot be told.
        /// </summary>
        int[] FencedReaders();
        /// <summary>
        /// A waiting checkpoint attempt left a WAL of <paramref name="walBytes"/> in place because
        /// the snapshot at <paramref name="oldestVersion"/> is still open. May raise a diagnostic event.
        /// </summary>
        void WalHeld(long walBytes, long checkpointBytes, int oldestVersion);
    }

    /// <summary>
    /// Cold snapshot installation is excluded for the entire WAL write batch.
    /// A single invalidation before its first overwrite therefore covers that batch.
    /// Coordinators that admit new snapshots concurrently must not implement this.
    /// </summary>
    internal interface IBatchedCoordinationSignals : ICoordinationSignals { }

    /// <summary>
    /// Experimental coordinator: the coordinator's engine reports the events that a
    /// client's direct snapshot open must not overlap (see docs/experimental-coordinator.md).
    /// Callbacks run on engine threads, possibly under engine locks; they must not call
    /// back into the engine.
    /// </summary>
    internal interface ICoordinationSignals
    {
        /// <summary>
        /// A checkpoint, format promotion or header rewrite starts. Raised before a
        /// checkpoint scans the shared-reader leases and before any data or WAL byte
        /// outside the append position changes.
        /// </summary>
        void StructuralBegin();

        /// <summary>The matching end; <paramref name="version"/> is the read version afterwards, or -1 if unchanged.</summary>
        void StructuralEnd(int version);

        /// <summary>A reclaimed WAL slot is about to be overwritten by a new frame.</summary>
        void SlotReused();

        /// <summary>A transaction became visible at <paramref name="version"/>.</summary>
        void Committed(int version);
    }
}
