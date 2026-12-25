using System;
using System.IO;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal sealed class ChecksummedWalFactory : IStreamFactory
    {
        private readonly IStreamFactory _inner;
        private readonly WalChecksum _checksum;
        private readonly Func<Exception, bool> _noteSyncFailure;
        internal ChecksummedWalFactory(IStreamFactory inner, WalChecksum checksum, Func<Exception, bool> noteSyncFailure = null)
        {
            _inner = inner;
            _checksum = checksum;
            _noteSyncFailure = noteSyncFailure;
        }
        public string Name => _inner.Name;
        public bool CloseOnDispose => _inner.CloseOnDispose;
        public Stream GetStream(bool canWrite, bool sequential, bool validationOnly = false)
        {
            try { return new ChecksummedWalStream(_inner.GetStream(canWrite, sequential, validationOnly), _checksum); }
            // Opening an encrypted log for writing syncs it. That sync can report the lost writes of a commit, as any other.
            catch (Exception ex) when (_noteSyncFailure != null && WriteFailure.IsSync(ex) && _noteSyncFailure(ex)) { throw; }
        }
        private long ContentLength => System.Math.Max(0, _inner.GetLength() - _checksum.JournalBytes);
        public long GetLength() => _checksum.Enabled ? ContentLength / WalChecksum.FrameSize * PAGE_SIZE : ContentLength;
        internal long TrailingBytes => _checksum.Enabled ? WalPadding.TrailingBytes(ContentLength) : ContentLength % PAGE_SIZE;
        public bool Exists() => _inner.Exists();
        public bool IsLocked() => _inner.IsLocked();
        public void Delete() => _inner.Delete();
        public void TrimCapacity(Stream stream) => _inner.TrimCapacity(stream);
        internal void SyncDirectory() { if (_inner is FileStreamFactory file) file.SyncDirectory(); }
        internal bool HoldReadLocks(bool hold) => !(_inner is FileStreamFactory file) || file.HoldReadLocks(hold);
        /// <summary>The WAL is a file (not a caller stream), so its syncs go through <see cref="NativeFileSync"/>.</summary>
        internal bool IsFile => _inner is FileStreamFactory;
        public void Dispose() => _inner.Dispose();
    }
}
