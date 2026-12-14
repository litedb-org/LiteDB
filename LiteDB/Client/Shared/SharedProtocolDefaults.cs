namespace LiteDB.Client.Shared
{
    internal static class SharedProtocolDefaults
    {
        internal static bool OneFile
        {
            get
            {
#if NET8_0_OR_GREATER
                return SharedMemoryAuthority.IsPlatformQualified;
#else
                return false;
#endif
            }
        }

        // Mapped Shared: a checkpoint may empty the WAL while other processes are attached, under
        // the reader-lease scan and the structural fence instead of exclusive DMS. A process-wide
        // default that a settings instance can override (see docs/shared-one-file-ownership.md).
        internal static bool TruncateWithPeers = true;

        // Default idle retention of a one-file Shared participant after its last Dispose, in milliseconds
        // (docs/shared-one-file-linger.md, "Choosing the default"). Zero closes synchronously.
        internal const int LingerMilliseconds = 1000;
    }
}
