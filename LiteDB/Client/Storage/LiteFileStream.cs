using System;
using System.IO;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB
{
    public partial class LiteFileStream<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(AotCompatibility.FileIdMembers)] TFileId> : Stream
    {
        /// <summary>
        /// Number of bytes on each chunk document to store
        /// </summary>
        public const int MAX_CHUNK_SIZE = 255 * 1024; // 255kb like GridFS

        private readonly ILiteCollection<LiteFileInfo<TFileId>> _files;
        private readonly ILiteCollection<BsonDocument> _chunks;
        private readonly LiteFileInfo<TFileId> _file;
        private readonly BsonValue _fileId;
        private readonly ILiteDatabase _db;
        private readonly ILiteCollection<BsonDocument> _records; // _files as stored
        private readonly FileAccess _mode;

        private long _streamPosition = 0;
        private int _currentChunkIndex = 0;
        private byte[] _currentChunkData = null;
        private int _positionInChunk = 0;
        private MemoryStream _buffer;
        private long _length;

        internal LiteFileStream(ILiteDatabase db, ILiteCollection<LiteFileInfo<TFileId>> files, ILiteCollection<BsonDocument> chunks, ILiteCollection<BsonDocument> records,
            LiteFileInfo<TFileId> file, BsonValue fileId, FileAccess mode, StorageGuard upload = null)
        {
            _db = db;
            _files = files;
            _chunks = chunks;
            _file = file;
            _fileId = fileId;
            _mode = mode;
            _records = records;

            if (mode == FileAccess.Read)
            {
                if (_file.Length < 0 || _file.Chunks < 0 || (_file.Length == 0) != (_file.Chunks == 0))
                    throw new LiteException(LiteException.INVALID_FORMAT, "File '{0}' has inconsistent length and chunk metadata.", _fileId);

                // As opened: a writer of the same LiteFileInfo changes it.
                _length = _file.Length;
                _chunkCount = _file.Chunks;
                _uploadDate = _file.UploadDate;
                _filename = _file.StoredFilename.Known ? _file.StoredFilename.Name : _file.Filename;

                // initialize first data block
                _currentChunkData = this.GetChunkData(_currentChunkIndex, 0);
            }
            else if(mode == FileAccess.Write)
            {
                _buffer = new MemoryStream(MAX_CHUNK_SIZE);
                _exclusive = upload != null;
                _guard = upload ?? new StorageGuard(db);
                this.Open();
            }
        }

        /// <summary>
        /// Get file information
        /// </summary>
        public LiteFileInfo<TFileId> FileInfo { get { return _file; } }

        public override long Length { get { return _length; } }

        public override bool CanRead { get { return _mode == FileAccess.Read; } }

        public override bool CanWrite { get { return _mode == FileAccess.Write; } }

        public override bool CanSeek { get { return _mode == FileAccess.Read; } }

        public override long Position
        {
            get { return _streamPosition; }
            set { if (_mode == FileAccess.Read) { this.SetReadStreamPosition(value); } else { throw new NotSupportedException(); } }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (_mode == FileAccess.Write)
            {
                throw new NotSupportedException();
            }

            switch (origin)
            {
                case SeekOrigin.Begin:
                    this.SetReadStreamPosition(offset);
                    break;
                case SeekOrigin.Current:
                    this.SetReadStreamPosition(_streamPosition + offset);
                    break;
                case SeekOrigin.End:
                    this.SetReadStreamPosition(Length + offset);
                    break;
            }
            return _streamPosition;
        }

        #region Dispose

        private bool _disposed = false;

        internal void Abort()
        {
            _disposed = true;
            _buffer?.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);

            if (_disposed) return;

            // Before the flush: when that fails, a second Dispose must not try to store incomplete content.
            _disposed = true;

            if (disposing && this.CanWrite)
            {
                try { if (_failure == null) this.WriteChunks(true); }
                finally { _buffer?.Dispose(); }
            }
        }

        #endregion

        #region Not supported operations

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        #endregion
    }
}
