using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using LiteDB.Engine;
using static LiteDB.Constants;

namespace LiteDB
{
    /// <summary>
    /// Represents a file inside storage collection
    /// </summary>
    public class LiteFileInfo<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(AotCompatibility.FileIdMembers)] TFileId>
    {
        public TFileId Id { get; internal set; }

        [BsonField("filename")]
        public string Filename { get; internal set; }

        [BsonField("mimeType")]
        public string MimeType { get; internal set; }

        [BsonField("length")]
        public long Length { get; internal set; } = 0;

        [BsonField("chunks")]
        public int Chunks { get; internal set; } = 0;

        [BsonField("uploadDate")]
        public DateTime UploadDate { get; internal set; } = DateTime.Now;

        [BsonField("metadata")]
        public BsonDocument Metadata { get; set; } = new BsonDocument();

        /// <summary>
        /// The name as the database returns it, once this object was read or stored. It can differ from the given name:
        /// a writer renames the file with its next flush, and the mapper or a read transform can change it, also to null.
        /// </summary>
        [BsonIgnore]
        internal (bool Known, string Name) StoredFilename { get; set; }

        /// <summary>
        /// Largest file record. The reserve is for the message around the record in the experimental
        /// coordinated mode, which would otherwise be refused after the content was written.
        /// </summary>
        private const int MAX_RECORD_SIZE = MAX_DOCUMENT_SIZE - 64;

        // database instances references
        private BsonValue _fileId;
        private ILiteDatabase _db;
        private ILiteCollection<LiteFileInfo<TFileId>> _files;
        private ILiteCollection<BsonDocument> _chunks;
        private ILiteCollection<BsonDocument> _records;

        internal void SetReference(BsonValue fileId, ILiteDatabase db, ILiteCollection<LiteFileInfo<TFileId>> files, ILiteCollection<BsonDocument> chunks, ILiteCollection<BsonDocument> records)
        {
            _fileId = fileId;
            _files = files;
            _chunks = chunks;
            _records = records;
            _db = db;
        }

        /// <summary>
        /// Open file stream to read from database
        /// </summary>
        public LiteFileStream<TFileId> OpenRead()
        {
            return new LiteFileStream<TFileId>(_db, _files, _chunks, _records, this, _fileId, FileAccess.Read);
        }

        /// <summary>
        /// Open file stream to write to database. The stored file keeps its old content until the stream is flushed or disposed.
        /// </summary>
        public LiteFileStream<TFileId> OpenWrite()
        {
            return this.OpenWrite(null);
        }

        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
            Justification = "Maps LiteFileInfo, whose members the constructor of LiteStorage keeps, and the file ID, for which that constructor warns.")]
        internal BsonDocument ToRecord(BsonMapper mapper) => mapper.ToDocument(this);

        internal LiteFileStream<TFileId> OpenWrite(StorageGuard upload)
        {
            // The file record is written last. Refuse one that cannot be stored before the caller writes the content.
            // A registered serializer or a custom mapping decides what the record holds. It expects one call for each
            // write, so make a second one only where the metadata is unusually deep, or large enough for an oversized
            // vector. A record that such code alone makes too large or too deep is found when it is written.
            if (DocumentWriteCheck.IsDeeperThan(this.Metadata, 32) ||
                (this.Metadata?.GetBytesCount(true) ?? 0) + (long)(this.Filename?.Length ?? 0) > ushort.MaxValue * 4)
            {
                var record = upload == null ? this.ToRecord(_db.Mapper) : upload.RunCallerCode(_records, () => this.ToRecord(_db.Mapper));
                DocumentWriteCheck.Validate(record);
                if (record.GetBytesCount(true) > MAX_RECORD_SIZE) throw LiteException.DocumentSizeExceeded(MAX_RECORD_SIZE);
            }

            return new LiteFileStream<TFileId>(_db, _files, _chunks, _records, this, _fileId, FileAccess.Write, upload);
        }

        /// <summary>
        /// Copy file content to another stream
        /// </summary>
        public void CopyTo(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));

            using (var reader = this.OpenRead())
            {
                reader.CopyTo(stream);
            }
        }

        /// <summary>
        /// Save file content to a external file
        /// </summary>
        public void SaveAs(string filename, bool overwritten = true)
        {
            if (filename.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(filename));

            using (var file = File.Open(filename, overwritten ? FileMode.Create : FileMode.CreateNew))
            {
                using (var stream = this.OpenRead())
                {
                    stream.CopyTo(file);
                }
            }
        }
    }
}