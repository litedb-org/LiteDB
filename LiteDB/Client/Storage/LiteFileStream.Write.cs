using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using static LiteDB.Constants;

namespace LiteDB
{
    public partial class LiteFileStream<TFileId> : Stream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_mode != FileAccess.Write) throw new NotSupportedException();
            this.ThrowIfEnded();

            _buffer.Write(buffer, offset, count);

            _streamPosition += count;

            if (_buffer.Length >= MAX_CHUNK_SIZE)
            {
                this.WriteChunks(false);
            }
        }

        /// <summary>
        /// Store everything written so far as the content of the file.
        /// </summary>
        public override void Flush()
        {
            if (_mode != FileAccess.Write) return;
            this.ThrowIfEnded();

            // write last unsaved chunks
            this.WriteChunks(true);
        }

        private void ThrowIfEnded()
        {
            if (_failed) throw new LiteException(0, "An earlier write to file '{0}' failed, so its new content is incomplete and was not stored. Open a new stream and write it again.", _fileId);
            if (_disposed) throw new ObjectDisposedException(nameof(LiteFileStream<TFileId>));
        }

        /// <summary>
        /// Consume all _buffer bytes and write to chunk collection. A flush also makes them the content of the file.
        /// </summary>
        private void WriteChunks(bool flush)
        {
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
            try
            {
                if (flush) this.Publish();
                else this.Append();

                _buffer = new MemoryStream();
                return;
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
                _failed = true; // here, so that an aborted thread cannot publish the content on its way out
                if (ex is not LiteException { StackExhausted: true }) this.Fail(ex);
            }

            // This runs queries, which need the stack that a refused document has used up.
            if (failure.SourceException is LiteException { StackExhausted: true }) this.Fail(failure.SourceException);
            failure.Throw();
        }

        private IEnumerable<byte[]> TakeBuffer()
        {
            _buffer.Seek(0, SeekOrigin.Begin);

            while (_buffer.Position < _buffer.Length)
            {
                var data = new byte[Math.Min(MAX_CHUNK_SIZE, _buffer.Length - _buffer.Position)];
                _buffer.Read(data, 0, data.Length);
                yield return data;
            }
        }

        private void InsertChunk(BsonValue id, byte[] data)
        {
            _guard.Write(() => _chunks.Insert(new[] { new BsonDocument { ["_id"] = id, ["data"] = data } }));
            _chunkCount++;
        }
    }
}
