namespace LiteDB.Engine
{
    /// <summary>
    /// A shared connection's diagnostic survives its short-lived file engines.
    /// This does not suppress subsequent engines' attempts to sync to the device.
    /// </summary>
    internal sealed class SharedDurabilityState
    {
        internal volatile bool Degraded;

        // Salt of a data file without a checkpoint whose header an earlier engine of this connection synced.
        private volatile byte[] _header;

        internal void KeepHeader(byte[] salt) => _header = salt;

        internal bool KnowsHeader(byte[] salt) => salt != null && _header != null && WalGeneration.Equal(salt, _header);
    }
}
