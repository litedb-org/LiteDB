namespace LiteDB.Client.Shared
{
    // ABI 2 bootstrap constants. These offsets never depend on configured capacity.
    // Lock bytes sit beyond mapped payload, including the largest supported map.
    internal static class SharedMemoryLayout
    {
        internal const int Major = 2;
        internal const int Page = 4096;
        internal const int EnvelopeBytes = 256;
        internal const int Control = 2 * Page;
        internal const int CommittedVersion = Control + 64;
        internal const int StructuralEpoch = Control + 128;
        internal const int ReuseEpoch = Control + 192;
        internal const int ResetEpoch = Control + 256;
        internal const int RecoveryOwner = Control + 320;
        internal const int WriterTenureEpoch = Control + 384;
        internal const int WriterOwner = Control + 392;
        internal const int FastAdmissionDisabled = Control + 448;
        internal const int WriterWake = Control + 1024;
        internal const int RequestSequence = Control + 1032;
        // Shared linger exclusive handoff (design 7.1): a counter. A requester that waits for idle
        // peers to leave increments it; an idle participant leaves at its next tick once the value
        // differs from the one it read when it became idle. Reserved and zero in ABI 2 (512-1023 and
        // everything past 1040 in the control page are unused; a reset zeroes the map), and no
        // earlier build reads it, so it needs no envelope, capability or version change. A counter
        // has no clock: a value left by a dead requester is just the value the next idle peer reads.
        internal const int ExclusiveSequence = Control + 1040;
        internal const int TenureRequest = 80;
        internal const int RequestExpiry = 88;
        internal const int Blocks = 4 * Page;
        internal const int ReaderOffset = 256;
        internal const int RequestOffset = 64;
        internal const int WakeOffset = 128;
        // Shared linger (design 7.1): 0 while the process is active (or runs a build without
        // linger); otherwise the tick at which its idle interval ends, then the start of its
        // drain until the slot is cleared. Written only by the owning process. These bytes are
        // reserved and zero in ABI 2 (a claim zeroes the whole block) and no earlier build
        // reads them, so the word needs no envelope, capability or version change: a non-zero
        // optional capability (envelope byte 56) would make every existing ABI-2 peer refuse.
        internal const int IdleUntil = 96;
        // 1 while this process's participant has only read-only access and never asked for the
        // writer; 0 otherwise, and in every build before it (same reserved, zeroed bytes as
        // IdleUntil). Written only by the owning process. A writable leaver may complete the data
        // file next to such a process: it never writes, so it can never finish the WAL itself.
        internal const int ReadOnlyAccess = 104;
        // 1 from the moment this process's last writable connection starts its idle step in Dispose
        // (Shared linger) until another connection of the process attaches; 0 otherwise, and in
        // every build before it (same reserved, zeroed bytes). Written only by the owning process.
        // A leaving process is not a peer in use: two writers that dispose together do not both
        // leave the data file to the other. Safety never depends on it (lease scan, fence, main).
        internal const int Leaving = 112;
        internal const int CoordinatorOffset = Control + 512;
        internal const int CoordinatorBytes = 512;
        internal const int DefaultProcesses = 256;
        internal const int DefaultGenerations = 256;
        internal const long Dms = 0x40000000;
        internal const long Write = Dms + 1;
        internal const long SlotLocks = Dms + 64;
        // One liveness byte per slot, held by the slot's owner for its whole life. Probes test this
        // byte, never the claim byte, so a probe (which on Windows takes the byte for a moment) can
        // never make a claimer skip a free slot.
        internal const long LivenessLocks = SlotLocks + 65536;
        // Envelope capability word: native range liveness on a dedicated liveness byte per slot.
        // A participant with another capability word never shares a map with this one; a first
        // opener resets a map left with another word (SharedMemoryEnvelope.IsOtherBuild).
        internal const long Capabilities = 2;
    }
}
