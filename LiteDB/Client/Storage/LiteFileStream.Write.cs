using System;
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
            this.ThrowIfClosed();
            _buffer.Write(buffer, offset, count);
            _streamPosition += count;

            if (_buffer.Length >= MAX_CHUNK_SIZE)
            {
                this.WriteChunks(false);
            }
        }

        public override void Flush()
        {
            // Nothing of a read stream is buffered.
            if (this.CanRead) return;
            this.ThrowIfClosed();
            // write last unsaved chunks
            this.WriteChunks(true);
        }

        private void ThrowIfClosed()
        {
            if (!this.CanWrite) throw new NotSupportedException();
            // The same error again: a StreamWriter around this stream flushes it in its Dispose, on the way out of a using block.
            if (_failure != null) ExceptionDispatchInfo.Capture(_failure).Throw();
            if (_disposed) throw new ObjectDisposedException(nameof(LiteFileStream<TFileId>));
        }

        /// <summary>
        /// Consume all _buffer bytes and write to chunk collection
        /// </summary>
        private void WriteChunks(bool flush)
        {
            try { this.InsertChunks(flush); }
            catch (Exception error)
            {
                // A chunk is missing now, and trying again would leave it out. The Dispose of a using block must
                // neither save the file without it nor replace this error with one of its own (#2803).
                this.Abort();
                _failure = error;
                throw;
            }
        }

        private void InsertChunks(bool flush)
        {
            // A stream can be older than the transaction that its first chunk is written in, which then has no lock yet:
            // the file comes before the chunks, as everywhere, or this writer and another one wait for each other.
            if (_file.Chunks == 0) _files.Update(Enumerable.Empty<LiteFileInfo<TFileId>>());

            var buffer = new byte[MAX_CHUNK_SIZE];
            var read = 0;

            _buffer.Seek(0, SeekOrigin.Begin);

            while ((read = _buffer.Read(buffer, 0, MAX_CHUNK_SIZE)) > 0)
            {
                var chunk = new BsonDocument
                {
                    ["_id"] = this.ChunkId(this.ChunkIndex(_file.Chunks++)) // zero-based index
                };

                // get chunk byte array part
                if (read != MAX_CHUNK_SIZE)
                {
                    var bytes = new byte[read];
                    Buffer.BlockCopy(buffer, 0, bytes, 0, read);
                    chunk["data"] = bytes;
                }
                else
                {
                    chunk["data"] = buffer;
                }

                // insert chunk part
                _chunks.Insert(chunk);
            }

            // if stream was closed/flush, update file too
            if (flush)
            {
                this.PublishStagedChunks();

                var uploadDate = DateTime.Now;
                if (uploadDate <= _file.UploadDate) uploadDate = _file.UploadDate.AddMilliseconds(1);
                _file.UploadDate = uploadDate;
                _file.Length = _streamPosition;

                _files.Upsert(_file);
            }

            _buffer = new MemoryStream();
        }
    }
}
