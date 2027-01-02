using System;
using System.IO;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// The registry of a connection that may read the database but not take part in its coordination: a read-only
    /// account cannot write <c>-shm</c>. It never gets a lease, so each of its reads owns the database mutex (and
    /// on Unix the <c>-lock</c> file, for which read access is enough) until its result is complete, as every
    /// Shared read did in 5.0.21. Writers and checkpoints of both Shared protocols need the same mutex, so
    /// nothing the read can still need is changed meanwhile, and nobody has to know about this reader.
    /// </summary>
    internal sealed class SharedProtectedReaders : ISharedReaderRegistry
    {
        private static IOException Refused() => new IOException("This read-only connection cannot publish its reads.");

        public IDisposable Register(int version) => throw Refused();
        public IDisposable RegisterUnscanned(int version) => throw Refused();
        public void Probe(int version) => throw Refused();
        public int? OldestVersion() => 0; // unknown, as for a registry that cannot be read
        public int[] LiveVersions() => null;
        public void Dispose() { }
    }
}
