using System;
using System.Collections.Generic;
using System.IO;

namespace LiteDB
{
    public partial class LiteFileStream<TFileId> : Stream
    {
        private const string CHUNK_RANGE = "_id BETWEEN { f: @0, n: @1 } AND { f: @0, n: @2 }";

        // A replacement keeps the previous chunks and writes the new ones under negative indexes, which
        // no reader covers, until the whole content has arrived. Then one write operation replaces the
        // old chunks and the file record together. What an ended process leaves behind there is removed
        // by the next writer of the file, or with the file.
        private const string STAGED_WRITER = "writer";
        private bool _staged;

        // Names the writer of a staged chunk: a second writer of the same file takes the staging range
        // over, and the first must then not publish the other's chunks as its own.
        private readonly BsonValue _writer = Guid.NewGuid();

        private bool _failed;

        private BsonDocument ChunkId(int index) => new BsonDocument { ["f"] = _fileId, ["n"] = index };

        private BsonDocument StagedId(int number) => this.ChunkId(int.MinValue + number);

        private void DeleteStaleStagedChunks() => _chunks.DeleteMany(CHUNK_RANGE, _fileId, int.MinValue, -1);

        /// <summary>
        /// Remove every chunk this writer inserted and leave the previous file as it was.
        /// </summary>
        internal void Discard()
        {
            this.Abort();
            if (_staged) this.DeleteOwnStagedChunks();
            else _chunks.DeleteMany(CHUNK_RANGE, _fileId, 0, int.MaxValue);
        }

        private void DeleteOwnStagedChunks() =>
            _chunks.DeleteMany(CHUNK_RANGE + " AND " + STAGED_WRITER + " = @3", _fileId, int.MinValue, -1, _writer);

        /// <summary>
        /// A failed write ends this writer: its content is incomplete, so nothing may publish it later.
        /// </summary>
        private void Fail(Exception error)
        {
            _failed = true;
            if (!_staged) return;
            // The next writer removes the chunks as well, so do not wait for a lock a second time.
            if (error is LiteException lex && lex.ErrorCode == LiteException.LOCK_TIMEOUT) return;
            try { this.DeleteOwnStagedChunks(); }
            catch (Exception) { }
        }

        /// <summary>
        /// Source of the operation that writes the file record. The engine asks for the record after it opened
        /// the transaction and locked the files, so the chunks written here are committed with the record, or
        /// not at all, also inside a transaction or a query of the caller. A second pass changes nothing.
        /// </summary>
        private IEnumerable<BsonDocument> Publish()
        {
            BsonDocument record = null;
            IEnumerable<BsonDocument> run()
            {
                if (record == null)
                {
                    if (_staged) this.ReplaceChunks();
                    foreach (var data in this.TakeBuffer()) this.InsertChunk(data, false);

                    var uploadDate = DateTime.Now;
                    if (uploadDate <= _file.UploadDate) uploadDate = _file.UploadDate.AddMilliseconds(1);
                    _file.UploadDate = uploadDate;
                    _file.Length = _streamPosition;

                    // The ID as the chunks have it: the collection of LiteFileInfo would generate one for 0 or an empty Guid.
                    var document = _mapper.ToDocument(_file);
                    document["_id"] = _fileId;
                    record = document;
                }
                yield return record;
            }
            return run();
        }

        private void ReplaceChunks()
        {
            _chunks.DeleteMany(CHUNK_RANGE, _fileId, 0, int.MaxValue);

            for (var number = 0; number < _file.Chunks; number++)
            {
                var stagedId = this.StagedId(number);
                var chunk = _chunks.FindById(stagedId);

                if (chunk == null || chunk[STAGED_WRITER] != _writer)
                    throw new LiteException(LiteException.INVALID_FORMAT,
                        "File '{0}' was not replaced: its new content was removed by another writer, a deletion or a rollback while the stream was open.", _fileId);

                _chunks.Delete(stagedId);
                chunk.Remove(STAGED_WRITER);
                chunk["_id"] = this.ChunkId(number);
                _chunks.Insert(chunk);
            }
        }
    }
}
