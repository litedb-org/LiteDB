using System;
using System.Collections.Generic;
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
        private readonly FileAccess _mode;

        private long _streamPosition = 0;
        private int _currentChunkIndex = 0;
        private byte[] _currentChunkData = null;
        private int _positionInChunk = 0;
        private MemoryStream _buffer;
        private Exception _failure;

        internal LiteFileStream(ILiteCollection<LiteFileInfo<TFileId>> files, ILiteCollection<BsonDocument> chunks, LiteFileInfo<TFileId> file, BsonValue fileId, FileAccess mode, bool preserveExisting = false)
        {
            _files = files;
            _chunks = chunks;
            _file = file;
            _fileId = fileId;
            _mode = mode;

            if (mode == FileAccess.Read)
            {
                if (_file.Length < 0 || _file.Chunks < 0 || (_file.Length == 0) != (_file.Chunks == 0))
                    throw new LiteException(LiteException.INVALID_FORMAT, "File '{0}' has inconsistent length and chunk metadata.", _fileId);
                // initialize first data block
                _currentChunkData = this.GetChunkData(_currentChunkIndex, 0);
            }
            else if(mode == FileAccess.Write)
            {
                _buffer = new MemoryStream(MAX_CHUNK_SIZE);
                // Decide staging on the chunk writer's version, the one the delete below
                // acts on. A read snapshot can lag behind it (a grouped commit still waiting
                // for its device barrier) and miss chunks that the delete then removes.
                // Update acquires the write lock without creating a collection, after the
                // file lock OpenWrite already holds.
                if (preserveExisting) _chunks.Update(Enumerable.Empty<BsonDocument>());
                _staged = preserveExisting && _chunks.Exists(CHUNK_RANGE, _fileId, 0, int.MaxValue);

                // Replacement also repairs missing or orphaned chunks. Metadata may
                // describe an interrupted upload, so its count is not an oracle.
                if (!_staged)
                {
                    var removed = false;
                    _files.Update(this.RemoveOldContent(() => removed = true));
                    // Without a file collection the update does nothing, but chunks can be left of one that was dropped.
                    if (!removed) _chunks.DeleteMany(CHUNK_RANGE, _fileId, 0, int.MaxValue);
                }
                _file.Length = 0;
                _file.Chunks = 0;
            }
        }

        /// <summary>Runs in the transaction of the update that enumerates it: the file is locked, and all of it is done or nothing.</summary>
        private IEnumerable<LiteFileInfo<TFileId>> RemoveOldContent(Action removing)
        {
            removing();
            _chunks.DeleteMany(CHUNK_RANGE, _fileId, 0, int.MaxValue);
            // When the new content is never completed, the record must not describe the chunks that did arrive: a
            // length without chunks makes every read refuse the file. Its name and metadata stay for the next
            // attempt. An empty file has no content to lose, and its record stays true. The stored record decides:
            // the info object can be older, or changed by an attempt that was rolled back. A count that a converter
            // of the caller stores as something else is left alone: the zero would not go through that converter.
            _files.UpdateMany("{ chunks: 0 }", BsonExpression.Create("_id = @0 AND length > 0 AND IS_INT32(chunks) = true", _fileId));
            yield break;
        }

        /// <summary>
        /// Get file information
        /// </summary>
        public LiteFileInfo<TFileId> FileInfo { get { return _file; } }

        public override long Length { get { return _file.Length; } }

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

            if (disposing && this.CanWrite)
            {
                this.Flush();
                _buffer?.Dispose();
            }

            _disposed = true;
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
