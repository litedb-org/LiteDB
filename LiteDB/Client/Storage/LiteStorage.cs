using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.ExceptionServices;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB
{
    /// <summary>
    /// Storage is a special collection to store files and streams.
    /// </summary>
    public class LiteStorage<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(AotCompatibility.FileIdMembers)] TFileId> : ILiteStorage<TFileId>
    {
        private readonly ILiteDatabase _db;
        private readonly ILiteCollection<LiteFileInfo<TFileId>> _files;
        private readonly ILiteCollection<BsonDocument> _chunks;
        private readonly ILiteCollection<BsonDocument> _records; // _files as stored

        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeFileIdMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        public LiteStorage(ILiteDatabase db, string filesCollection, string chunksCollection)
        {
            // The ordinary mapper reads and writes file records, so converters, attributes, mapper events and mapper
            // overrides apply to them as they always did. Trimming must therefore keep the members of LiteFileInfo.
            AotCompatibility.KeepMappedMembers<LiteFileInfo<TFileId>>();

            _db = db;
            _files = db.GetCollection<LiteFileInfo<TFileId>>(filesCollection);
            _chunks = db.GetCollection(chunksCollection);
            _records = db.GetCollection(filesCollection);
        }

        #region Find Files

        /// <summary>
        /// Find a file inside datafile and returns LiteFileInfo instance. Returns null if not found
        /// </summary>
        public LiteFileInfo<TFileId> FindById(TFileId id)
        {
            if (id == null) throw new ArgumentNullException(nameof(id));

            var fileId = _db.Mapper.SerializeFileId(id);

            var file = _files.FindCurrent(fileId);

            if (file == null) return null;

            file.SetReference(fileId, _db, _files, _chunks, _records);
            file.StoredFilename = (true, file.Filename);

            return file;
        }

        /// <summary>
        /// Find all files that match with predicate expression.
        /// </summary>
        public IEnumerable<LiteFileInfo<TFileId>> Find(BsonExpression predicate)
        {
            var query = _files.QueryCurrent();

            if (predicate != null)
            {
                query = query.Where(predicate);
            }

            foreach (var file in query.ToEnumerable())
            {
                var fileId = _db.Mapper.SerializeFileId(file.Id);

                file.SetReference(fileId, _db, _files, _chunks, _records);
                file.StoredFilename = (true, file.Filename);

                yield return file;
            }
        }

        /// <summary>
        /// Find all files that match with predicate expression.
        /// </summary>
        public IEnumerable<LiteFileInfo<TFileId>> Find(string predicate, BsonDocument parameters) => this.Find(BsonExpression.Create(predicate, parameters));

        /// <summary>
        /// Find all files that match with predicate expression.
        /// </summary>
        public IEnumerable<LiteFileInfo<TFileId>> Find(string predicate, params BsonValue[] args) => this.Find(BsonExpression.Create(predicate, args));

        /// <summary>
        /// Find all files that match with predicate expression.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
            Justification = "The predicate reads LiteFileInfo, whose members the constructor keeps, and the file ID, for which the constructor warns. " +
                "LINQ rejects captured application objects for string IDs, the only storage that can be reached without that warning.")]
        public IEnumerable<LiteFileInfo<TFileId>> Find(Expression<Func<LiteFileInfo<TFileId>, bool>> predicate) => this.Find(_db.Mapper.GetExpression(predicate));

        /// <summary>
        /// Find all files inside file collections
        /// </summary>
        public IEnumerable<LiteFileInfo<TFileId>> FindAll() => this.Find((BsonExpression)null);

        /// <summary>
        /// Returns if a file exisits in database
        /// </summary>
        public bool Exists(TFileId id)
        {
            if (id == null) throw new ArgumentNullException(nameof(id));

            var fileId = _db.Mapper.SerializeFileId(id);

            return _files.ExistsCurrent("_id = @0", fileId);
        }

        #endregion

        #region Upload

        /// <summary>
        /// Open/Create new file storage and returns linked Stream to write operations.
        /// An existing file keeps its content and metadata until the stream is flushed or disposed, which replaces both
        /// together. If that fails, the file stays as it was, except when only the checkpoint after the commit failed. The last writer that opens a file wins, an earlier one gets an error.
        /// Replacing a large file this way copies the new content once more at the end: it needs up to about four times that
        /// size and the size of the old file for a while, and locks the files meanwhile. Upload outside a transaction needs less.
        /// Disposing the stream stores what was written so far, also after an error of the caller: use Upload for a source that can fail.
        /// </summary>
        public LiteFileStream<TFileId> OpenWrite(TFileId id, string filename, BsonDocument metadata = null)
        {
            return this.OpenWrite(id, this.SerializeId(id), filename, metadata, null);
        }

        private LiteFileStream<TFileId> OpenWrite(TFileId id, BsonValue fileId, string filename, BsonDocument metadata, StorageGuard upload)
        {
            var name = Path.GetFileName(filename);
            var mimeType = MimeTypeConverter.GetMimeType(filename);

            // Caller transactions must take the same file-before-chunk locks as
            // Upload and Delete. Update acquires a lock without creating a collection.
            _files.Update(Enumerable.Empty<LiteFileInfo<TFileId>>());

            // checks if file exists
            var file = upload == null ? this.FindById(id) : upload.RunCallerCode(_records, () => this.FindById(id));

            if (file == null)
            {
                file = new LiteFileInfo<TFileId>
                {
                    Id = id,
                    Filename = name,
                    MimeType = mimeType,
                    Metadata = metadata ?? new BsonDocument()
                };

                // set files/chunks instances
                file.SetReference(fileId, _db, _files, _chunks, _records);
            }
            else
            {
                // if filename/metada was changed
                file.Filename = name;
                file.MimeType = mimeType;
                file.Metadata = metadata ?? file.Metadata;
            }

            return file.OpenWrite(upload);
        }

        private BsonValue SerializeId(TFileId id)
        {
            if (id == null) throw new ArgumentNullException(nameof(id));

            var fileId = _db.Mapper.SerializeFileId(id);
            if (fileId == null || fileId.IsNull) throw new ArgumentNullException(nameof(id));
            return fileId;
        }

        /// <summary>
        /// Upload a file based on stream data
        /// Content and metadata are committed together, and a failed upload leaves the previous file intact.
        /// Without a caller transaction Upload runs in its own and rolls it back on failure. Inside a caller
        /// transaction a failing source stream only removes what this upload wrote, so the caller still decides
        /// between Commit and Rollback; replacing an existing file there writes each chunk twice. A failing
        /// engine operation rolls the whole transaction back, as for every other write. Metadata that is too
        /// large, too deeply nested or holds a too long vector is refused before anything is written, and leaves
        /// the caller's transaction open.
        /// The source is read while the file and chunk collections are write-locked, which is what keeps the
        /// upload atomic. A slow source (a network stream) therefore delays every other file write, up to the
        /// lock timeout, for as long as it takes to arrive: buffer such a source before uploading it.
        /// </summary>
        public LiteFileInfo<TFileId> Upload(TFileId id, string filename, Stream stream, BsonDocument metadata = null)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));

            // Runs code of the caller, so before the transaction of the upload begins.
            var fileId = this.SerializeId(id);

            // Refused while the caller's transaction has an open query.
            var ownsTransaction = _db.BeginTrans();
            var guard = new StorageGuard(_db);
            LiteFileStream<TFileId> writer = null;
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
            try
            {
                writer = this.OpenWrite(id, fileId, filename, metadata, ownsTransaction ? guard : null);
                // Whole chunks per write keep the stored chunk layout independent of how the source delivers.
                var buffer = new byte[LiteFileStream<TFileId>.MAX_CHUNK_SIZE];
                int buffered;
                while ((buffered = ReadSource(stream, buffer, writer, ownsTransaction)) > 0)
                {
                    writer.Write(buffer, 0, buffered);
                }
                writer.Dispose();
                if (ownsTransaction && !_db.Commit())
                    throw new LiteException(0, "File '{0}' was not stored: the transaction of its upload was ended by another operation.", id);
                return writer.FileInfo;
            }
            catch (Exception uploadError)
            {
                writer?.Abort();
                if (ownsTransaction && !guard.IsReplaced()) this.RollbackUpload(uploadError);
                failure = ExceptionDispatchInfo.Capture(uploadError);
            }

            failure.Throw();
            return null;
        }

        private static int ReadSource(Stream source, byte[] buffer, LiteFileStream<TFileId> writer, bool ownsTransaction)
        {
            try
            {
                var total = 0;
                int read;
                while (total < buffer.Length && (read = source.Read(buffer, total, buffer.Length - total)) > 0)
                {
                    total += read;
                }
                return total;
            }
            catch (Exception sourceError) when (!ownsTransaction)
            {
                // The source failed between engine calls, so the caller's transaction is still
                // alive: take back this upload's writes and leave the decision to the caller.
                try { writer.Discard(); }
                catch (Exception undoError)
                {
                    throw new LiteException(0, new AggregateException(sourceError, undoError),
                        "Upload failed ({0}) and its partial writes could not be removed ({1}). The failed engine operation rolled back the surrounding transaction or closed the engine.",
                        sourceError.Message, undoError.Message);
                }
                throw;
            }
        }

        private void RollbackUpload(Exception uploadError)
        {
            try
            {
                _db.Rollback();
            }
            catch (Exception rollbackError)
            {
                if (Reported(uploadError, rollbackError)) return;

                throw new LiteException(0, new AggregateException(uploadError, rollbackError),
                    "Upload failed ({0}) and its transaction could not be rolled back ({1}).", uploadError.Message, rollbackError.Message);
            }
        }

        /// <summary>
        /// An engine that stopped during the upload throws the failure that stopped it again, itself or as the
        /// inner exception. The upload error can be that failure, wrap it, or carry it as the one of its own rollback.
        /// </summary>
        private static bool Reported(Exception uploadError, Exception rollbackError)
        {
            if (rollbackError == uploadError.InnerException) return true;
            // A close ended the transaction: the upload error says so and names what failed before it.
            if (IsClosed(uploadError) && IsClosed(rollbackError)) return true;
            foreach (var stopped in new[] { rollbackError, rollbackError.InnerException })
            {
                if (stopped == null) continue;
                if (stopped == uploadError || uploadError.Carries(SecondaryFailure.StatementRollback, stopped)) return true;
            }
            return false;
        }

        private static bool IsClosed(Exception error) => error is LiteException { ErrorCode: LiteException.ENGINE_DISPOSED };

        /// <summary>
        /// Upload a file based on file system data
        /// </summary>
        public LiteFileInfo<TFileId> Upload(TFileId id, string filename)
        {
            if (filename.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(filename));

            using (var stream = File.OpenRead(filename))
            {
                return this.Upload(id, Path.GetFileName(filename), stream);
            }
        }

        /// <summary>
        /// Update metadata on a file. File must exist.
        /// </summary>
        public bool SetMetadata(TFileId id, BsonDocument metadata)
        {
            if (id == null) throw new ArgumentNullException(nameof(id));

            var fileId = _db.Mapper.SerializeFileId(id);
            if (fileId == null || fileId.IsNull) throw new ArgumentNullException(nameof(id));
            if (!_files.ExistsCurrent("_id = @0", fileId)) return false;

            // Update enumerates after acquiring the file collection write lock.
            // Read and map the current record inside that same transaction so
            // serializer hooks remain intact and cannot overwrite a newer upload.
            IEnumerable<BsonDocument> update()
            {
                var stored = _records.PeekStored(fileId);
                var file = this.FindById(id);
                if (file == null) yield break;
                file.Metadata = metadata ?? new BsonDocument();
                var record = file.ToRecord(_db.Mapper);

                // The mapper can have stored the same file: the record it was given belongs to the content before.
                var current = _records.PeekStored(fileId);
                if (current == null) yield break;
                if (!current.Equals(stored))
                    throw new LiteException(LiteException.INVALID_FORMAT, "The metadata of file '{0}' was not changed: the file was replaced while its record was serialized.", fileId);
                yield return record;
            }

            return (_records is LiteCollection<BsonDocument> records ? records.UpdateStored(update()) : _records.Update(update())) > 0;
        }

        #endregion

        #region Download

        /// <summary>
        /// Load data inside storage and returns as Stream
        /// </summary>
        public LiteFileStream<TFileId> OpenRead(TFileId id)
        {
            var file = this.FindById(id);

            if (file == null) throw LiteException.FileNotFound(id.ToString());

            return file.OpenRead();
        }

        /// <summary>
        /// Copy all file content to a steam
        /// </summary>
        public LiteFileInfo<TFileId> Download(TFileId id, Stream stream)
        {
            var file = this.FindById(id) ?? throw LiteException.FileNotFound(id.ToString());

            file.CopyTo(stream);

            return file;
        }

        /// <summary>
        /// Copy all file content to a file
        /// </summary>
        public LiteFileInfo<TFileId> Download(TFileId id, string filename, bool overwritten)
        {
            var file = this.FindById(id) ?? throw LiteException.FileNotFound(id.ToString());

            file.SaveAs(filename, overwritten);

            return file;
        }

        #endregion

        #region Delete

        /// <summary>
        /// Delete file content and metadata together in the active write transaction.
        /// </summary>
        public bool Delete(TFileId id)
        {
            if (id == null) throw new ArgumentNullException(nameof(id));

            // get Id as BsonValue
            var fileId = _db.Mapper.SerializeFileId(id);
            if (fileId == null || fileId.IsNull) throw new ArgumentNullException(nameof(id));

            // An absent record can belong to an unfinished incremental OpenWrite.
            // Returning here preserves its chunks and does not create a collection.
            if (!_files.ExistsCurrent("_id = @0", fileId)) return false;

            return this.WriteWithFileLock(() =>
            {
                var deleted = _files.Delete(fileId);
                if (deleted)
                {
                    // negative indexes: content that an interrupted replacement left behind
                    _chunks.DeleteMany("_id BETWEEN { f: @0, n: @1 } AND { f: @0, n: @2 }", fileId, int.MinValue, int.MaxValue);
                }
                return deleted;
            });
        }

        private TResult WriteWithFileLock<TResult>(Func<TResult> write)
        {
            var result = default(TResult);
            IEnumerable<LiteFileInfo<TFileId>> batch()
            {
                // Update enumerates after acquiring its write lock and transaction.
                // Yield no documents: nested storage writes form the atomic batch.
                // Forwarding engines retain the normal single-pass enumeration contract.
                result = write();
                yield break;
            }
            _files.Update(batch());
            return result;
        }

        #endregion
    }
}
