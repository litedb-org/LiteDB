using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB
{
    public partial class LiteFileStream<TFileId> : Stream
    {
        private Dictionary<int, long> _chunkLengths = new Dictionary<int, long>();
        private readonly DateTime _uploadDate;
        private readonly string _filename;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_mode != FileAccess.Read) throw new NotSupportedException();
            if (_streamPosition == Length)
            {
                return 0;
            }

            var bytesLeft = count;

            var start = (_streamPosition, _currentChunkIndex, _currentChunkData, _positionInChunk);
            try
            {
                this.CopyChunks(buffer, offset, ref bytesLeft);
            }
            catch
            {
                // The caller got no bytes, so the next call must not go on behind them.
                (_streamPosition, _currentChunkIndex, _currentChunkData, _positionInChunk) = start;
                throw;
            }

            return count - bytesLeft;
        }

        private void CopyChunks(byte[] buffer, int offset, ref int bytesLeft)
        {
            while (_currentChunkData != null && bytesLeft > 0)
            {
                var bytesToCopy = Math.Min(bytesLeft, _currentChunkData.Length - _positionInChunk);

                Buffer.BlockCopy(_currentChunkData, _positionInChunk, buffer, offset, bytesToCopy);

                _positionInChunk += bytesToCopy;
                bytesLeft -= bytesToCopy;
                offset += bytesToCopy;
                _streamPosition += bytesToCopy;

                if (_positionInChunk >= _currentChunkData.Length)
                {
                    _positionInChunk = 0;

                    _currentChunkData = this.GetChunkData(++_currentChunkIndex, _streamPosition);
                }
            }
        }

        private byte[] GetChunkData(int index, long startPosition)
        {
            if (index >= _chunkCount)
            {
                if (_streamPosition != Length)
                    throw new LiteException(LiteException.INVALID_FORMAT, "File '{0}' ended before its declared length.", _fileId);
                return null;
            }

            var chunk = _chunks.FindCurrent(this.ChunkId(index));

            // Chunks are fetched lazily. Refuse to splice chunks from a replacement
            // into a reader that was opened for the previous file version. Asked after
            // the chunk was read: a replacement can come between the two. In a transaction of the caller this
            // shows only the record of its first read, so a replacement between its first reads of the two
            // collections goes unnoticed.
            var current = _files.FindCurrent(_fileId);
            if (current == null || !IsSameDate(current.UploadDate, _uploadDate) || current.Length != _length ||
                current.Chunks != _chunkCount || current.Filename != _filename)
                throw new LiteException(LiteException.INVALID_FORMAT,
                    "File '{0}' changed while it was being read. Open a new reader.", _fileId);

            // if chunk is null there is no more chunks
            byte[] result = chunk?["data"].AsBinary;
            if (result == null || result.Length == 0)
                throw new LiteException(LiteException.INVALID_FORMAT, "File '{0}' has a missing or empty chunk at index {1}.", _fileId, index);
            if (startPosition + result.Length > Length)
                throw new LiteException(LiteException.INVALID_FORMAT, "File '{0}' holds more chunk data than its declared length allows, found at chunk index {1}.", _fileId, index);

            _chunkLengths[index] = result.Length;
            return result;
        }

        private void SetReadStreamPosition(long newPosition)
        {
            if (newPosition < 0)
            {
                throw new ArgumentOutOfRangeException();
            }
            if (newPosition >= Length)
            {
                _streamPosition = Length;
                return;
            }

            var start = (_streamPosition, _currentChunkIndex, _currentChunkData, _positionInChunk);
            try
            {
                _streamPosition = newPosition;
                this.LoadChunkAtPosition();
            }
            catch
            {
                (_streamPosition, _currentChunkIndex, _currentChunkData, _positionInChunk) = start;
                throw;
            }
        }

        private void LoadChunkAtPosition()
        {
            // calculate new chunk position
            long seekStreamPosition = 0;
            int loadedChunk = _currentChunkIndex;
            int newChunkIndex = 0;
            while (seekStreamPosition <= _streamPosition)
            {
                if (_chunkLengths.TryGetValue(newChunkIndex, out long length))
                {
                    seekStreamPosition += length;
                }
                else
                {
                    loadedChunk = newChunkIndex;
                    _currentChunkData = GetChunkData(newChunkIndex, seekStreamPosition);
                    seekStreamPosition += _currentChunkData.Length;
                }
                newChunkIndex++;
            }
            
            newChunkIndex--;
            seekStreamPosition -= _chunkLengths[newChunkIndex];
            _positionInChunk = (int)(_streamPosition - seekStreamPosition);
            _currentChunkIndex = newChunkIndex;
            if (loadedChunk != _currentChunkIndex)
            {
                _currentChunkData = GetChunkData(_currentChunkIndex, seekStreamPosition);
            }
        }
    }
}
