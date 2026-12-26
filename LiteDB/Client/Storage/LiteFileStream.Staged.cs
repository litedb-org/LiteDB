using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;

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

        // Upload in its own transaction, which locks the files and is rolled back as a whole. It writes over the
        // stored file at once.
        private readonly bool _exclusive;

        // Stored in a marker beside the chunks while the stream is open. Every other writer and a deletion
        // remove the marker: without it, the chunks of this file may no longer be ours.
        // An exclusive writer stores it with its first chunk: an empty file needs no chunks collection.
        private readonly BsonValue _writer = Guid.NewGuid();
        private bool _marked;

        private int _chunkCount;
        private int _publishedChunks;

        // The record this stream stored, as the database returns it. Null before the first flush.
        private LiteFileInfo<TFileId> _published;

        // Its marker counts them. A rollback restores the marker with an earlier count.
        private int _publications;

        // The stored record itself, when the database could not return it because the caller's code failed.
        private BsonDocument _unread;

        // The stored record when an exclusive writer took over the file. Before its first chunk, that writer has no
        // marker, and only the record shows another one.
        private BsonDocument _previous;

        private bool _failed;

        private BsonValue ChunkId(int number) => new BsonDocument { ["f"] = _fileId, ["n"] = number };

        private BsonValue NewChunkId(int number) => this.ChunkId(_replaces ? MARKER + 1 + number : number);

        private void DeleteChunks(int first, int last) => _chunks.DeleteMany(CHUNK_RANGE, _fileId, first, last);

        /// <summary>
        /// Remove the marker and all chunks that no reader uses: staged ones, and those behind the count in the record.
        /// Without a record that is every chunk, of an upload that never ended. The caller holds the lock of the files.
        /// </summary>
        private void DeleteUnpublished()
        {
            this.DeleteChunks(MARKER, -1);

            var record = FindStored(_records, _fileId);
            if (record == null) this.DeleteChunks(0, int.MaxValue);
            else if (record["chunks"].IsNumber && record["length"].IsNumber)
            {
                // Chunks of a damaged record may be all that is left of the file: then the count is too small for the length.
                var count = record["chunks"].AsInt32;
                var length = record["length"].AsInt64;
                if (length >= 0 && length <= (long)count * MAX_CHUNK_SIZE) this.DeleteChunks(count, int.MaxValue);
            }
        }

        /// <summary>
        /// Read a document as it is stored and lock its collection: without the ReadTransform of the caller, which
        /// would be applied twice to a copied chunk.
        /// </summary>
        private static BsonDocument FindStored(ILiteCollection<BsonDocument> collection, BsonValue id) =>
            FindStored(collection, "_id = @0", id);

        /// <summary>
        /// The stored record without a lock: a writer that holds only the chunks must not wait for the files.
        /// </summary>
        private BsonDocument PeekRecord()
        {
            var query = _records.QueryCurrent().Where("_id = @0", _fileId);
            (query as LiteQueryable<BsonDocument>)?.SkipReadTransform();
            return query.FirstOrDefault();
        }

        private static BsonDocument FindStored(ILiteCollection<BsonDocument> collection, string predicate, params BsonValue[] args)
        {
            var query = collection.Query().Where(predicate, args);
            (query as LiteQueryable<BsonDocument>)?.SkipReadTransform();
            return query.ForUpdate().FirstOrDefault();
        }

        private bool OwnsMarker() => FindStored(_chunks, this.ChunkId(MARKER))?["w"] == _writer;

        private bool OwnsPublished()
        {
            var marker = FindStored(_chunks, this.ChunkId(MARKER));
            return marker != null && marker["w"] == _writer && marker["p"] == _publications;
        }

        private BsonDocument Marker(int publications) => new BsonDocument { ["_id"] = this.ChunkId(MARKER), ["w"] = _writer, ["p"] = publications };

        /// <summary>
        /// Whether no other writer or deletion has taken the file over, and nothing published was rolled back. Runs no code of the caller.
        /// </summary>
        private bool OwnsChunks() => _marked ? this.OwnsPublished() :
            FindStored(_chunks, CHUNK_RANGE, _fileId, MARKER, int.MaxValue) == null && IsSameRecord(this.PeekRecord(), _previous);

        /// <summary>
        /// Whether the chunks and the record are still as this writer left them. The marker shows other writers,
        /// deletions and a rollback of what this stream has published. The record shows a writer of an older version.
        /// </summary>
        private bool IsUnchanged(LiteFileInfo<TFileId> current)
        {
            if (!this.OwnsChunks()) return false;
            if (!_marked) return true;
            if (_unread != null) return IsSameVersion(this.PeekRecord(), _unread);
            if (_published == null) return _replaces || _exclusive || current == null;
            return IsSameContent(current, _published);
        }

        /// <summary>
        /// Take the file over from earlier writers. The last one to open it wins.
        /// </summary>
        private void Open()
        {
            this.InTransaction(() =>
            {
                _replaces = !_exclusive && FindStored(_records, _fileId) != null;
                if (_exclusive)
                {
                    this.DeleteChunks(MARKER, int.MaxValue);
                    _previous = FindStored(_records, _fileId);
                }
                else
                {
                    this.DeleteUnpublished();
                    this.Mark();
                }
            });
        }

        private void Mark()
        {
            _chunks.Insert(this.Marker(_publications));
            _marked = true;
        }

        /// <summary>
        /// Run storage operations as one: in a transaction of its own, or in that of the caller. A transaction locks
        /// the files before the chunks, like every other storage operation. One that only adds a chunk needs no
        /// lock of the files, unless the transaction goes on.
        /// </summary>
        private void InTransaction(Action work, bool chunksOnly = false)
        {
            var owned = false;
            try
            {
                owned = _db.BeginTrans();
            }
            catch (LiteException ex) when (ex.ErrorCode == LiteException.TRANSACTION_IN_USE)
            {
                // The caller's transaction has an open query. Every operation joins that transaction.
            }

            try
            {
                if (owned && _exclusive)
                    throw new LiteException(0, "File '{0}' was not stored: the source of its content ended the transaction of the upload.", _fileId);

                // An empty update only takes the lock.
                if (!owned || !chunksOnly) _files.Update(Enumerable.Empty<LiteFileInfo<TFileId>>());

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
        /// The mapper and the ReadTransform run code of the caller, which could end the transaction: each write after
        /// that would be stored by itself. So they run inside a write operation. It refuses a Commit, and it
        /// fails when its transaction was rolled back. An error of the caller's code alone leaves the transaction usable.
        /// </summary>
        private static T RunCallerCode<T>(ILiteCollection<BsonDocument> collection, Func<T> code)
        {
            var result = default(T);
            var ran = false;
            ExceptionDispatchInfo error = null;
            // An update would not read its documents while the collection does not exist.
            try { collection.Upsert(Source()); }
            // An error that ended the transaction too is the one to report.
            catch (Exception) when (error != null) { }
            error?.Throw();
            if (!ran) throw new LiteException(0, "The database did not read the documents of a write operation.");
            return result;

            IEnumerable<BsonDocument> Source()
            {
                ran = true;
                try { result = code(); }
                catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
                yield break;
            }
        }

        /// <summary>
        /// A custom engine can read the documents of an operation before it begins. Then nothing guards the caller's code.
        /// </summary>
        private void RequireTransaction()
        {
            bool ended;
            try { ended = _db.BeginTrans(); }
            catch (LiteException ex) when (ex.ErrorCode == LiteException.TRANSACTION_IN_USE) { return; }
            if (!ended) return;
            _db.Rollback();
            throw new LiteException(0, "File '{0}' was not stored: its transaction was ended while its record was read or serialized.", _fileId);
        }

        /// <summary>
        /// Add the buffered content behind the chunks written so far.
        /// </summary>
        private void Append() => this.InTransaction(() =>
        {
            // Locks the chunks, so no other writer can take the file over before the end of this transaction.
            var unchanged = RunCallerCode(_chunks, () =>
                this.IsUnchanged(_unread != null || _published == null && (_replaces || _exclusive) ? null : _files.FindCurrent(_fileId)));
            if (!unchanged) throw this.NotReplaced();
            if (!_marked) this.Mark();
            foreach (var data in this.TakeBuffer()) this.InsertChunk(this.NewChunkId(_chunkCount), data);
        }, chunksOnly: true);

        /// <summary>
        /// Remove everything this writer has not published and leave the previous file as it was.
        /// </summary>
        internal void Discard()
        {
            this.Abort();
            this.InTransaction(() =>
            {
                if (this.OwnsMarker()) this.DeleteUnpublished();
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
            var filename = _file.StoredFilename;
            var stored = false;
            try
            {
                this.InTransaction(() => stored = this.Replace());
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
                    _file.StoredFilename = filename;
                }
            }

            if (!stored) return;
            if (!_disposed) _publications++;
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
            var record = RunCallerCode(_records, this.CreateRecord);
            this.RequireTransaction();

            // The code of the caller can have stored, opened or deleted the same file since the first check.
            var stored = record == null ? null : FindStored(_records, _fileId);
            if (record != null && !this.OwnsChunks()) record = this.Superseded();

            if (record == null)
            {
                if (_disposed && this.OwnsMarker()) this.DeleteUnpublished();
                return false;
            }

            // The ID as the chunks have it: the collection of LiteFileInfo would generate one for 0 or an empty Guid.
            // A stored file keeps its ID, which can differ from this one where the collation finds no difference.
            record["_id"] = stored?["_id"] ?? _fileId;

            try { this.Store(record); }
            catch
            {
                // Something is written already, which the caller must not commit.
                try { _db.Rollback(); }
                catch (Exception) { }
                throw;
            }
            return true;
        }

        /// <summary>
        /// The record of the new content, or null when another writer has replaced what this stream stored.
        /// </summary>
        private BsonDocument CreateRecord()
        {
            var current = _files.FindCurrent(_fileId);

            if (!this.IsUnchanged(current)) return this.Superseded();

            // A rollback of the caller can have removed some.
            for (var number = _publishedChunks; number < _chunkCount; number++)
            {
                if (!_chunks.ExistsCurrent("_id = @0", this.NewChunkId(number))) throw this.NotReplaced();
            }

            _file.UploadDate = NextUploadDate(current);
            _file.Length = _streamPosition;
            _file.Chunks = _chunkCount + (int)((_buffer.Length + MAX_CHUNK_SIZE - 1) / MAX_CHUNK_SIZE);

            return _db.Mapper.ToDocument(_file);
        }

        /// <summary>
        /// Another writer has the file: an error if this stream has content that is not stored, otherwise no record.
        /// </summary>
        private BsonDocument Superseded()
        {
            if (_published == null || _chunkCount > _publishedChunks || _buffer.Length > 0) throw this.NotReplaced();
            return null;
        }

        private void Store(BsonDocument record)
        {
            if (_replaces)
            {
                // Also repairs missing or orphaned chunks: the old record may describe an interrupted upload.
                this.DeleteChunks(0, int.MaxValue);

                for (var number = 0; number < _chunkCount; number++)
                {
                    var stagedId = this.NewChunkId(number);
                    var chunk = FindStored(_chunks, stagedId) ?? throw this.NotReplaced();
                    _chunks.Delete(stagedId);
                    chunk["_id"] = this.ChunkId(number);
                    _chunks.Insert(chunk);
                }
            }

            foreach (var data in this.TakeBuffer()) this.InsertChunk(this.ChunkId(_chunkCount), data);

            _records.Upsert(record["_id"], record);
            if (_marked && !_disposed) _chunks.Update(this.Marker(_publications + 1));

            // As a reader gets them. The name must not replace the given one, which the next flush stores again.
            _unread = null;
            _published = RunCallerCode(_records, () =>
            {
                try { return _files.FindCurrent(_fileId); }
                // The file is stored. An error of the caller's code is one of its next read, and a failure of the
                // database ends this operation.
                catch (Exception)
                {
                    _unread = FindStored(_records, _fileId);
                    return new LiteFileInfo<TFileId> { UploadDate = _file.UploadDate, Length = _file.Length, Chunks = _file.Chunks, Filename = _file.Filename };
                }
            });
            if (_published != null) (_file.StoredFilename, _file.UploadDate) = ((true, _published.Filename), _published.UploadDate);

            // The code of the caller can have opened the next writer meanwhile, which has its own marker.
            if (_disposed && _marked && this.OwnsMarker()) _chunks.Delete(this.ChunkId(MARKER));
        }

        private LiteException NotReplaced() => new LiteException(LiteException.INVALID_FORMAT,
            "File '{0}' was not replaced: it or its new content was changed by another writer, a deletion or a rollback while the stream was open.", _fileId);

        private static bool IsSameContent(LiteFileInfo<TFileId> current, LiteFileInfo<TFileId> other) =>
            current != null && IsSameDate(current.UploadDate, other.UploadDate) && current.Length == other.Length && current.Chunks == other.Chunks;

        // A mapper that names these fields differently leaves only the marker to tell versions apart.
        private static bool IsSameVersion(BsonDocument current, BsonDocument other) =>
            current != null && other != null && new[] { "uploadDate", "length", "chunks" }.All(x => current[x] == other[x]);

        // A registered mapper names the fields as it likes, so compare all. A change of the metadata is no other content.
        private static bool IsSameRecord(BsonDocument current, BsonDocument other)
        {
            if (current == null || other == null) return current == null && other == null;
            return Fields(current).Equals(Fields(other));

            BsonDocument Fields(BsonDocument record)
            {
                var fields = new BsonDocument();
                foreach (var field in record.GetElements())
                {
                    if (!field.Key.Equals("metadata", StringComparison.OrdinalIgnoreCase)) fields[field.Key] = field.Value;
                }
                return fields;
            }
        }

        // The pragma UTC_DATE decides in which kind the database returns a date.
        private static bool IsSameDate(DateTime first, DateTime second) => first.ToUniversalTime() == second.ToUniversalTime();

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
