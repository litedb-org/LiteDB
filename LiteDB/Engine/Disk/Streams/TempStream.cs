using System;
using System.IO;
using LiteDB.Client.Shared;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Implement a temporary stream that uses MemoryStream until get LIMIT bytes, then copy all to tempoary disk file and delete on dispose
    /// Can be pass 
    /// </summary>
    public class TempStream : Stream
    {
        private Stream _stream = new MemoryStream();
        private string _filename = null;
        private readonly long _maxMemoryUsage;
        private string _database;

        public TempStream(string filename = null, long maxMemoryUsage = 10485760 /* 10MB */)
        {
            _maxMemoryUsage = maxMemoryUsage;
            _filename = filename;
        }

        /// <summary>For the sorts of an engine: each engine has a file of its own beside the database, whose name no other file can have.</summary>
        internal static TempStream Beside(string database) => new TempStream { _database = database };

        /// <summary>
        /// Indicate that stream are all in memory
        /// </summary>
        public bool InMemory => _stream is MemoryStream;

        /// <summary>
        /// Indicate that stream is now on this
        /// </summary>
        public bool InDisk => _stream is FileStream;

        /// <summary>
        /// Get temp disk filename (if null will be generate only when create file)
        /// </summary>
        public string Filename => _filename;

        public override bool CanRead => _stream.CanRead;

        public override bool CanSeek => _stream.CanWrite;

        public override bool CanWrite => _stream.CanWrite;

        public override long Length => _stream.Length;

        public override long Position { get => _stream.Position; set => this.Seek(value, SeekOrigin.Begin); }

        public override void Flush() => _stream.Flush();

        public override int Read(byte[] buffer, int offset, int count) => _stream.Read(buffer, offset, count);

        public override void SetLength(long value) => _stream.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => _stream.Write(buffer, offset, count);

        internal void TrimCapacity()
        {
            if (_stream is MemoryStream memory)
            {
                memory.Capacity = checked((int)memory.Length);
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var position =
                origin == SeekOrigin.Begin ? offset :
                origin == SeekOrigin.Current ? _stream.Position + offset :
                _stream.Position - offset;

            // when offset pass limit first time, change current _stream from MemoryStrem to FileStream with TempFilename()
            if (position > _maxMemoryUsage && this.InMemory)
            {
                var given = _filename;
                var file = _filename != null ? Open(_filename, FileMode.CreateNew) : this.OpenBeside() ?? this.OpenTemporary();

                // copy data from memory to disk
                var current = _stream.Position;
                try
                {
                    _stream.Position = 0;
                    _stream.CopyTo(file);
                    file.Flush();
                }
                catch
                {
                    // A full disk: go on in memory, and without a file that a later try could not create.
                    _stream.Position = current;
                    try { file.Dispose(); } catch (IOException) { }
                    File.Delete(_filename);
                    _filename = given;
                    throw;
                }

                // dispose MemoryStream
                _stream.Dispose();

                // and replace with FileStream
                _stream = file;
            }

            return _stream.Seek(offset, origin);
        }

        private static FileStream Open(string filename, FileMode mode, FileOptions options = FileOptions.None) =>
            new FileStream(filename, mode, FileAccess.ReadWrite, FileShare.None, PAGE_SIZE, FileOptions.RandomAccess | options);

        // Null without a database, or where this account cannot create a file beside it.
        private FileStream OpenBeside()
        {
            if (!File.Exists(_database)) return null;
            var filename = FileHelper.GetSuffixFile(_database, "-tmp-" + Guid.NewGuid().ToString("N"), false);
            try
            {
                DatabaseFileRights.Create(filename, _database);
                // Windows deletes it with the last handle, also after a kill.
                var file = Open(filename, FileMode.OpenOrCreate, FileOptions.DeleteOnClose);
                // Unix keeps the content until the handle closes. So a killed process leaves nothing there either.
                if (!DatabaseFileIdentity.Windows) File.Delete(filename);
                _filename = filename;
                return file;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
        }

        private FileStream OpenTemporary()
        {
            var filename = Path.Combine(Path.GetTempPath(), "litedb_" + Guid.NewGuid() + ".db");
            DatabaseFileRights.CreatePrivate(filename); // the temp folder is open to every account
            var file = Open(filename, FileMode.OpenOrCreate);
            _filename = filename; // only now: a later try must not take it for the caller's
            return file;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);

            _stream.Dispose();

            // if any file was created, let's delete now
            if (this.InDisk)
            {
                File.Delete(_filename);
            }
        }
    }
}
