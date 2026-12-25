using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB
{
    public partial class LiteFileStream<TFileId> : Stream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            this.ThrowIfFailed();

            _streamPosition += count;

            _buffer.Write(buffer, offset, count);

            if (_buffer.Length >= MAX_CHUNK_SIZE)
            {
                this.WriteChunks(false);
            }
        }

        public override void Flush()
        {
            this.ThrowIfFailed();

            // write last unsaved chunks
            this.WriteChunks(true);
        }

        private void ThrowIfFailed()
        {
            if (_failed) throw new LiteException(0, "An earlier write to file '{0}' failed, so its new content is incomplete and was not stored. Open a new stream and write it again.", _fileId);
        }

        /// <summary>
        /// Consume all _buffer bytes and write to chunk collection. A flush also makes them the content of the file.
        /// </summary>
        private void WriteChunks(bool flush)
        {
            try
            {
                if (flush)
                {
                    _records.Upsert(this.Publish());
                    _staged = false;
                }
                else
                {
                    foreach (var data in this.TakeBuffer()) this.InsertChunk(data, _staged);
                }
            }
            catch (Exception ex)
            {
                this.Fail(ex);
                throw;
            }

            _buffer = new MemoryStream();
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

        private void InsertChunk(byte[] data, bool staged)
        {
            var number = _file.Chunks++; // zero-based index
            var chunk = new BsonDocument
            {
                ["_id"] = staged ? this.StagedId(number) : this.ChunkId(number),
                ["data"] = data
            };
            if (staged) chunk[STAGED_WRITER] = _writer;

            _chunks.Insert(chunk);
        }
    }
}
