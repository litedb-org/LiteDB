#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Threading;

namespace LiteDB.Client.Shared
{
    // A facade owns one reference; each actual escaping result owns its record.
    internal sealed class SharedMemoryReaders : ISharedReaderRegistry
    {
        private SharedMemoryReaderTable _table;
        internal SharedMemoryReaderTable Table => _table;
        // A writable connection's facade: the table counts it, so the last writable one to leave runs
        // the idle step even when read-only connections of this process remain.
        private readonly bool _writable;
        internal bool Writable => _writable;
        // Its connection's Dispose began (SharedMemoryReaderTable.LastWritableToLeave). Guarded by the table gate.
        internal bool Leaving;
        // Parked (Shared linger, design 5.1): the participant this facade's reference was given up to as
        // its idle reference. The facade is detached; a later Dispose detaches nothing. Guarded by the table gate.
        private SharedMemoryReaderTable _surrendered;
        // A refused park already captured the stamp, and it refused: the last release does not capture again.
        private volatile bool _stampRefused;
        internal SharedMemoryReaders(SharedMemoryReaderTable table, bool writable = false)
        {
            table.AttachFacade(writable);
            _table = table;
            _writable = writable;
        }
        public IDisposable Register(int version) => (_table ?? throw new ObjectDisposedException(nameof(SharedMemoryReaders))).Register(version);
        public IDisposable RegisterUnscanned(int version) => this.Register(version);
        public void Probe(int version) { if (_table == null) throw new ObjectDisposedException(nameof(SharedMemoryReaders)); }
        public int[] LiveVersions() => _table?.LiveVersions();
        public int? OldestVersion()
        {
            var versions = this.LiveVersions();
            return versions == null ? 0 : versions.Length == 0 ? (int?)null : versions.Min();
        }
        // A listener must not run on the finalizer thread.
        ~SharedMemoryReaders() { CloseReports.RaiseLater(this.Dispose); }
        public void Dispose()
        {
            GC.SuppressFinalize(this);
            Interlocked.Exchange(ref _table, null)?.DetachFacade(this, _stampRefused);
        }

        /// <summary>Offer the connection for parking in its participant (design 6.2, T1). False leaves the facade attached.</summary>
        internal bool TryPark(LiteDB.SharedEngine connection, LiteDB.Engine.EngineSettingsFingerprint fingerprint) =>
            Volatile.Read(ref _table)?.TryPark(this, connection, fingerprint) == true;

        internal void RefuseStamp() => _stampRefused = true;

        /// <summary>Under the table gate: the facade's reference became the participant's idle reference.</summary>
        internal void SurrenderLocked(SharedMemoryReaderTable table)
        {
            _surrendered = table;
            Volatile.Write(ref _table, null);
        }

        /// <summary>Under the table gate: an opener adopted the parked connection; the idle reference is this facade's again.</summary>
        internal void ReattachLocked()
        {
            _stampRefused = false;
            Volatile.Write(ref _table, _surrendered);
            _surrendered = null;
        }
    }
}
#endif
