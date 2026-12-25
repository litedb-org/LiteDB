using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LiteDB
{
    public partial class LiteFileStream<TFileId> : Stream
    {
        private const string CHUNK_RANGE = "_id BETWEEN { f: @0, n: @1 } AND { f: @0, n: @2 }";

        // A replacement writes its chunks under negative indexes, which no reader covers, until the whole
        // content has arrived. Then one transaction replaces the old chunks and the file record together.
        // What an ended process leaves behind there is removed by the next writer of the file, or with the file.
        // False only for an upload in its own transaction, which is as good.
        private readonly bool _staged;

        // Part of the staged IDs: two writers of one file must not take each other's chunks for their own.
        private readonly BsonValue _writer = Guid.NewGuid();

        private int _chunkCount;
        private int _publishedChunks;

        // The record this stream stored, as the database returns it. Null before the first flush.
        private LiteFileInfo<TFileId> _published;

        private bool _failed;

        private BsonValue ChunkId(int number) => new BsonDocument { ["f"] = _fileId, ["n"] = number };

        // One above the bottom: the range that finds them starts at an ID without a writer.
        private BsonValue StagedId(int number) =>
            new BsonDocument { ["f"] = _fileId, ["n"] = int.MinValue + 1 + number, ["w"] = _writer };

        private void DeleteLiveChunks() => _chunks.DeleteMany(CHUNK_RANGE, _fileId, 0, int.MaxValue);

        private void DeleteStagedChunks() => _chunks.DeleteMany(CHUNK_RANGE, _fileId, int.MinValue, -1);

        private void DeleteOwnStagedChunks() =>
            _chunks.DeleteMany(CHUNK_RANGE + " AND _id.w = @3", _fileId, int.MinValue, -1, _writer);

        /// <summary>
        /// Remove every chunk this writer staged and leave the previous file as it was.
        /// </summary>
        internal void Discard()
        {
            this.Abort();
            this.DeleteOwnStagedChunks();
        }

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
        /// Make everything written so far the content of the stored file, or change nothing.
        /// </summary>
        private void Publish()
        {
            var length = _file.Length;
            var chunks = _file.Chunks;
            var uploadDate = _file.UploadDate;
            var published = false;
            try
            {
                if (_staged) published = this.PublishInTransaction();
                else
                {
                    var record = this.Replace();
                    published = true;
                    _records.Upsert(_fileId, record);
                }
            }
            catch
            {
                published = false;
                throw;
            }
            finally
            {
                if (!published)
                {
                    _file.Length = length;
                    _file.Chunks = chunks;
                    _file.UploadDate = uploadDate;
                }
            }

            if (!published) return;
            _publishedChunks = _chunkCount;
            _length = _streamPosition;
        }

        private bool PublishInTransaction()
        {
            bool owned;
            try
            {
                owned = _db.BeginTrans();
            }
            catch (LiteException ex) when (ex.ErrorCode == 0)
            {
                // The caller's transaction has an open query, which BeginTrans refuses to join. A write joins it.
                return this.PublishInWrite();
            }

            try
            {
                // Files before chunks, like every other storage operation. An empty update only takes the lock.
                _files.Update(Enumerable.Empty<LiteFileInfo<TFileId>>());

                var record = this.Replace();
                if (record != null)
                {
                    _records.Upsert(_fileId, record);
                    if (!_disposed) _published = _files.FindById(_fileId);
                }

                if (owned && !_db.Commit())
                    throw new LiteException(0, "File '{0}' was not stored: its transaction was ended while it was written.", _fileId);

                return record != null;
            }
            catch
            {
                // Without a transaction to roll back this changes nothing; the first error is the one to report.
                if (owned)
                {
                    try { _db.Rollback(); }
                    catch (Exception) { }
                }
                throw;
            }
        }

        /// <summary>
        /// Publish inside the write of the file record: the engine asks for the record after it entered the
        /// transaction and locked the files.
        /// </summary>
        private bool PublishInWrite()
        {
            BsonDocument record = null;
            var started = false;
            IEnumerable<BsonDocument> run()
            {
                if (started) throw new LiteException(0, "The record of file '{0}' was asked for twice in one write.", _fileId);
                started = true;
                record = this.Replace();
                if (record != null) yield return record;
            }
            _records.Upsert(run());
            if (record != null && !_disposed) _published = _files.FindById(_fileId);
            return record != null;
        }

        /// <summary>
        /// Put the new chunks in place of the old ones and return the record to store with them, inside a
        /// transaction that holds the lock of the files. Everything that can be refused without an engine write
        /// is refused before the first one, which leaves a transaction of the caller usable. Null when another
        /// writer has replaced what this stream stored, and nothing was written here since.
        /// </summary>
        private BsonDocument Replace()
        {
            var current = _files.FindById(_fileId);

            if (_published != null && !IsSameContent(current, _published))
            {
                if (_chunkCount == _publishedChunks && _buffer.Length == 0) return null;
                throw this.NotReplaced();
            }

            if (_staged)
            {
                for (var number = _publishedChunks; number < _chunkCount; number++)
                {
                    if (!_chunks.Exists("_id = @0", this.StagedId(number))) throw this.NotReplaced();
                }
            }

            _file.UploadDate = NextUploadDate(current);
            _file.Length = _streamPosition;
            _file.Chunks = _chunkCount + (int)((_buffer.Length + MAX_CHUNK_SIZE - 1) / MAX_CHUNK_SIZE);

            // The ID as the chunks have it: the collection of LiteFileInfo would generate one for 0 or an empty Guid.
            var record = _db.Mapper.ToDocument(_file);
            record["_id"] = _fileId;

            if (_staged)
            {
                // Also repairs missing or orphaned chunks: the old record may describe an interrupted upload.
                if (_published == null) this.DeleteLiveChunks();

                for (var number = _publishedChunks; number < _chunkCount; number++)
                {
                    var stagedId = this.StagedId(number);
                    var chunk = _chunks.FindById(stagedId) ?? throw this.NotReplaced();
                    _chunks.Delete(stagedId);
                    chunk["_id"] = this.ChunkId(number);
                    _chunks.Insert(chunk);
                }
            }

            foreach (var data in this.TakeBuffer()) this.InsertChunk(this.ChunkId(_chunkCount), data);

            return record;
        }

        private LiteException NotReplaced() => new LiteException(LiteException.INVALID_FORMAT,
            "File '{0}' was not replaced: it or its new content was changed by another writer, a deletion or a rollback while the stream was open.", _fileId);

        private static bool IsSameContent(LiteFileInfo<TFileId> current, LiteFileInfo<TFileId> other) =>
            current != null && current.UploadDate == other.UploadDate && current.Length == other.Length && current.Chunks == other.Chunks;

        /// <summary>
        /// Readers and writers recognise the version of a file by its date, so each one is stored with a later
        /// date than the one before, in the milliseconds that the database keeps.
        /// </summary>
        private static DateTime NextUploadDate(LiteFileInfo<TFileId> current)
        {
            var next = DateTime.UtcNow;
            next = next.AddTicks(-(next.Ticks % TimeSpan.TicksPerMillisecond));

            if (current != null)
            {
                var previous = current.UploadDate.ToUniversalTime();
                if (previous >= next && previous < DateTime.MaxValue.AddDays(-2)) next = previous.AddMilliseconds(1);
            }

            return next.ToLocalTime();
        }
    }
}
