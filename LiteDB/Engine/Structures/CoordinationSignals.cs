namespace LiteDB.Engine
{
    /// <summary>Writable admission and terminal fencing for an owned mapped tenure.</summary>
    internal interface IWriteAdmissionSignals : IBatchedCoordinationSignals
    {
        void ValidateWrite();
        void FenceUncertain();
        /// <summary>A commit that opted out of durability (DurableCommits = false) reached the OS cache only.</summary>
        void FenceOptedOut();
        /// <summary>Nonzero while only opted-out commits fence the publication; see <see cref="RepairOptedOut"/>.</summary>
        long OptedOutSerial { get; }
        /// <summary>
        /// Clear an opted-out fence after the caller read <see cref="OptedOutSerial"/>, then the last
        /// confirmed <paramref name="version"/>, then synced the WAL and its directory verifiably.
        /// False changes nothing: the fence stays for a later repair or the next protected opener.
        /// </summary>
        bool RepairOptedOut(long serial, int version);
        void Stopped(long tenure);
        void BindState(EngineState state, long tenure);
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
