using System;
using System.IO;
using System.Linq;

namespace LiteDB
{
    public partial class LiteFileStream<TFileId> : Stream
    {
        private const string CHUNK_RANGE = "_id BETWEEN { f: @0, n: @1 } AND { f: @0, n: @2 }";
        private const int MARKER = int.MinValue;

        // Readers use the chunks from zero up to the count in the file record. A writer of a stored file puts
        // its chunks under negative indexes until the whole content has arrived. Then one transaction
        // replaces the old chunks and the record together. Without a record, and behind the chunks that this
        // stream has published, a chunk goes to its final place at once.
        // What an ended process leaves behind is removed by the next writer of the file, or with the file.
        private bool _replaces;

        // Upload in its own transaction, which locks the files and is rolled back as a whole.
        private readonly bool _exclusive;

        // Stored in a marker beside the chunks while the stream is open. Every other writer and a deletion
        // remove the marker: without it, the chunks of this file may no longer be ours.
        private readonly BsonValue _writer = Guid.NewGuid();

        private int _chunkCount;
        private int _publishedChunks;

        // The record this stream stored, as the database returns it. Null before the first flush.
        private LiteFileInfo<TFileId> _published;

        private bool _failed;

        private BsonValue ChunkId(int number) => new BsonDocument { ["f"] = _fileId, ["n"] = number };

        private BsonValue NewChunkId(int number) => this.ChunkId(_replaces ? MARKER + 1 + number : number);

        private void DeleteChunks(int first, int last) => _chunks.DeleteMany(CHUNK_RANGE, _fileId, first, last);

        private bool IsOwner() => _exclusive || _chunks.FindById(this.ChunkId(MARKER))?["w"] == _writer;

        /// <summary>
        /// Take the file over from earlier writers. The last one to open it wins.
        /// </summary>
        private void Open()
        {
            if (_exclusive)
            {
                this.DeleteChunks(MARKER, int.MaxValue);
                return;
            }

            this.InTransaction(() =>
            {
                _replaces = _records.Exists("_id = @0", _fileId);
                // Chunks without a record belong to an upload that never ended.
                this.DeleteChunks(MARKER, _replaces ? -1 : int.MaxValue);
                _chunks.Insert(new BsonDocument { ["_id"] = this.ChunkId(MARKER), ["w"] = _writer });
            });
        }

        /// <summary>
        /// Run storage operations as one: in a transaction of its own, or in that of the caller.
        /// </summary>
        private void InTransaction(Action work)
        {
            var owned = false;
            try
            {
                owned = _db.BeginTrans();
            }
            catch (LiteException ex) when (ex.ErrorCode == LiteException.TRANSACTION_OPEN_CURSORS)
            {
                // The caller's transaction has an open query. Every operation joins that transaction.
            }

            try
            {
                // Files before chunks, like every other storage operation. An empty update only takes the lock.
                _files.Update(Enumerable.Empty<LiteFileInfo<TFileId>>());

                work();

                if (owned && !_db.Commit())
                    throw new LiteException(0, "File '{0}' was not stored: its transaction was ended while it was written.", _fileId);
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
        /// Remove everything this writer has not published and leave the previous file as it was.
        /// </summary>
        internal void Discard()
        {
            this.Abort();
            this.InTransaction(() =>
            {
                if (!this.IsOwner()) return;
                this.DeleteChunks(MARKER, -1);
                if (!_replaces) this.DeleteChunks(_publishedChunks, int.MaxValue);
            });
        }

        /// <summary>
        /// A failed write ends this writer: its content is incomplete, so nothing may publish it later.
        /// </summary>
        private void Fail(Exception error)
        {
            _failed = true;
            if (_exclusive) return;
            // The next writer removes the chunks as well, so do not wait for a lock a second time.
            if (error is LiteException lex && lex.ErrorCode == LiteException.LOCK_TIMEOUT) return;
            try { this.Discard(); }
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
            var stored = false;
            try
            {
                if (_exclusive) stored = this.Replace();
                else this.InTransaction(() => stored = this.Replace());
            }
            catch
            {
                stored = false;
                throw;
            }
            finally
            {
                if (!stored)
                {
                    _file.Length = length;
                    _file.Chunks = chunks;
                    _file.UploadDate = uploadDate;
                }
            }

            if (!stored) return;
            _replaces = false;
            _publishedChunks = _chunkCount;
            _length = _streamPosition;
        }

        /// <summary>
        /// Put the new content and its record in place of the old ones, inside a transaction that holds the lock
        /// of the files. Everything that can be refused without an engine write is refused before the first one,
        /// which leaves a transaction of the caller usable. False when another writer has replaced what this
        /// stream stored, and nothing was written here since.
        /// </summary>
        private bool Replace()
        {
            var current = _files.FindById(_fileId);
            var owner = this.IsOwner();

            if (!owner || (_published != null && !IsSameContent(current, _published)))
            {
                if (_published == null || _chunkCount > _publishedChunks || _buffer.Length > 0) throw this.NotReplaced();
                if (owner && _disposed) _chunks.Delete(this.ChunkId(MARKER));
                return false;
            }

            if (!_exclusive)
            {
                // A rollback of the caller can have removed some.
                for (var number = _publishedChunks; number < _chunkCount; number++)
                {
                    if (!_chunks.Exists("_id = @0", this.NewChunkId(number))) throw this.NotReplaced();
                }
            }

            _file.UploadDate = NextUploadDate(current);
            _file.Length = _streamPosition;
            _file.Chunks = _chunkCount + (int)((_buffer.Length + MAX_CHUNK_SIZE - 1) / MAX_CHUNK_SIZE);

            // The ID as the chunks have it: the collection of LiteFileInfo would generate one for 0 or an empty Guid.
            var record = _db.Mapper.ToDocument(_file);
            record["_id"] = _fileId;

            if (_replaces)
            {
                // Also repairs missing or orphaned chunks: the old record may describe an interrupted upload.
                this.DeleteChunks(0, int.MaxValue);

                for (var number = 0; number < _chunkCount; number++)
                {
                    var stagedId = this.NewChunkId(number);
                    var chunk = _chunks.FindById(stagedId) ?? throw this.NotReplaced();
                    _chunks.Delete(stagedId);
                    chunk["_id"] = this.ChunkId(number);
                    _chunks.Insert(chunk);
                }
            }

            foreach (var data in this.TakeBuffer()) this.InsertChunk(this.ChunkId(_chunkCount), data);

            _records.Upsert(_fileId, record);

            if (!_disposed) _published = _files.FindById(_fileId);
            else if (!_exclusive) _chunks.Delete(this.ChunkId(MARKER));

            return true;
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
