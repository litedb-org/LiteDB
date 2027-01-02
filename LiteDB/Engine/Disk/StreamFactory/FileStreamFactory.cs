using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// FileStream disk implementation of disk factory
    /// [ThreadSafe]
    /// </summary>
    internal partial class FileStreamFactory : IStreamFactory
    {
        private readonly string _filename;
        private readonly string _password;
        private readonly bool _readonly;
        private readonly bool _hidden;
        private readonly bool _useAesStream;
        private readonly bool _isLog;
        private readonly bool _durableCommits;
        private readonly bool _mappedShared;
        private readonly bool _sharedSidecar;
        private readonly string _database;
        private readonly Action<string> _setHiddenAttribute;
        private readonly SharedFileHandles _handles;
        // The first page shows that the log is encrypted. One open asks for its length several times. Another log can
        // take the name of this one later: a length that would mean an empty log is never answered from this.
        private volatile bool _encryptedLogSeen;
#if DEBUG || TESTING
        internal Action BeforeReadLength;
        internal Action BeforeReadFirstPage;
        internal Action BeforeValidationOpen;

        // Test hook for the sharing rules of another platform: called before an open (it may throw as the
        // system would) and again with the stream.
        internal static Action<string, FileAccess, FileShare, FileStream> AroundOpen;
#endif

        public FileStreamFactory(
            string filename,
            string password,
            bool readOnly,
            bool hidden,
            bool useAesStream = true,
            Action<string> setHiddenAttribute = null,
            bool isLog = false,
            SharedFileHandles handles = null,
            bool durableCommits = true,
            bool mappedShared = false,
            bool sharedSidecar = false,
            string database = null)
        {
            _filename = filename;
            _password = password;
            _readonly = readOnly;
            _hidden = hidden;
            _useAesStream = useAesStream;
            _isLog = isLog;
            _durableCommits = durableCommits;
            _mappedShared = mappedShared;
            _sharedSidecar = sharedSidecar;
            _database = database;
            _setHiddenAttribute = setHiddenAttribute ?? (value => File.SetAttributes(value, FileAttributes.Hidden));
            _handles = handles;
            if (mappedShared && !System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                System.Runtime.InteropServices.OSPlatform.Windows)) _reads = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
        }

        /// <summary>
        /// Get data filename
        /// </summary>
        public string Name => Path.GetFileName(_filename);

        /// <summary>
        /// Create new data file FileStream instance based on filename
        /// </summary>
        public Stream GetStream(bool canWrite, bool sequencial, bool validationOnly = false)
        {
            if (validationOnly && canWrite) throw new ArgumentException("Validation streams must be read-only.");
            var write = canWrite && (_readonly == false);

            var fileMode = _readonly || validationOnly ? System.IO.FileMode.Open : System.IO.FileMode.OpenOrCreate;
            var fileAccess = write ? FileAccess.ReadWrite : FileAccess.Read;
            // Cached shared handles let every shared process open, write and delete the
            // files; exclusive openers are still refused while a writable handle is open.
            // Mapped tenure already retains the writable core. Its WAL must be
            // an exact FileStream for grouped device barriers and path diagnostics;
            // the SafeFileHandle-based cache lease loses both capabilities.
            var cached = _handles != null && (!write || (SharedFileHandles.CacheWriters && !_mappedShared));
            // Mapped admission and WRITE serialize writers independently of file
            // handles. Bootstrap/final-close cores have no facade handle cache,
            // but must coexist with idle cached handles and retained snapshots.
            var fileShare = _mappedShared ? SharedFileHandles.Share : write ? FileShare.Read : FileShare.ReadWrite;
            var fileOptions = sequencial ? FileOptions.SequentialScan : FileOptions.RandomAccess;

#if NET8_0_OR_GREATER
            // Windows serializes every operation on a synchronous file object, including
            // the group's FlushFileBuffers and a follower's Write/Length. Overlapped
            // handles permit independent operations; WalFileStream still waits for each
            // synchronous Write before its ticket can be captured. Keep sharing unchanged.
            // Cache-only commits have no concurrent device barrier to overlap and use
            // the cheaper synchronous writes. Durability is fixed for this open.
            // Shared handle leases retain their existing synchronous-handle contract.
            var overlapped = write && _isLog && _durableCommits && _handles == null && System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                System.Runtime.InteropServices.OSPlatform.Windows);
#endif

            // Only a hidden (temporary) file uses this answer.
            var isNewFile = write && _hidden && this.Exists() == false;
#if DEBUG || TESTING
            if (validationOnly) BeforeValidationOpen?.Invoke();
#endif
            // A Shared WAL can be absent at authority open: check every open or create.
            if (_sharedSidecar) LiteDB.Client.Shared.SharedSidecarMounts.RequireLog(_filename);
            // Unix: a log or sort file is created with the rights of its data file.
            if (write && _database != null) LiteDB.Client.Shared.DatabaseFileRights.Create(_filename, _database);


            // Readers stay open while the log is emptied and written again, and a buffer would keep the old bytes. Whole
            // pages never use it, but the first reads of a log are short.
            var bufferSize = _isLog && !write ? 1 : PAGE_SIZE;

            FileStream stream;
            try
            {
#if DEBUG || TESTING
                AroundOpen?.Invoke(_filename, fileAccess, cached ? SharedFileHandles.Share : fileShare, null);
#endif
                stream = cached
                    ? _handles.Open(_filename, fileMode, fileAccess, bufferSize, fileOptions)
#if NET8_0_OR_GREATER
                    : overlapped ? new WalFileStream(_filename, fileMode, fileAccess, fileShare, PAGE_SIZE, fileOptions)
#endif
                    : new FileStream(_filename,
                        fileMode,
                        fileAccess,
                        fileShare,
                        bufferSize,
                        fileOptions);
#if DEBUG || TESTING
                AroundOpen?.Invoke(_filename, fileAccess, cached ? SharedFileHandles.Share : fileShare, stream);
#endif
            }
            catch (IOException ex) when (_readonly && !canWrite &&
                (ex is FileNotFoundException || ex is DirectoryNotFoundException))
            {
                throw new LiteException(LiteException.FILE_NOT_FOUND, ex,
                    "File '{0}' does not exist and cannot be created in read-only mode.", _filename);
            }

            if (isNewFile)
            {
                try
                {
                    _setHiddenAttribute(_filename);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }

            if (!write) this.TrackRead(stream);
            Stream reader = validationOnly ? new ValidationReadStream(stream) : (Stream)stream;
            if (_password == null || !_useAesStream) return reader;
            return _isLog ? EncryptedLogPreamble.Open(_password, reader) :
                DiskService.OpenEncryptedData(_password, reader);
        }

        /// <summary>
        /// Get the logical file length without modifying the file.
        /// </summary>
        public long GetLength()
        {
            // if not file do not exists, returns 0
            if (!this.Exists()) return 0;

            long length;
            try
            {
#if DEBUG || TESTING
                BeforeReadLength?.Invoke();
#endif
                length = new FileInfo(_filename).Length;
            }
            catch (IOException ex) when (_readonly &&
                (ex is FileNotFoundException || ex is DirectoryNotFoundException))
            {
                throw new LiteException(LiteException.FILE_NOT_FOUND, ex,
                    "File '{0}' does not exist and cannot be created in read-only mode.", _filename);
            }

            if (_password == null || length == 0)
            {
                return length;
            }

            // A partial encrypted preamble is treated as an interrupted creation.
            // Any other short, non-empty input must still reach validation.
            if (length < PAGE_SIZE)
            {
                using (var stream = new FileStream(
                    _filename,
                    System.IO.FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    1,
                    FileOptions.SequentialScan))
                {
                    if (_isLog)
                    {
                        using (var reader = EncryptedLogPreamble.Open(_password, stream)) return reader.Length;
                    }
                    return stream.ReadByte() == 1 ? 0 : length;
                }
            }

            // A log of zeros is empty. A plain log of one page or frame is not an encrypted one without frames: opening
            // it tells.
            if (_isLog && (!_encryptedLogSeen || length < 2 * PAGE_SIZE))
            {
                try
                {
#if DEBUG || TESTING
                    BeforeReadFirstPage?.Invoke();
#endif
                    using (var stream = new FileStream(_filename, System.IO.FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan))
                    {
                        if (EncryptedLogPreamble.IsBlank(stream)) return 0;
                        if (length < 2 * PAGE_SIZE && HeaderJournal.HoldsPlainPage(stream)) return length;
                    }
                }
                // Another process removed the empty log.
                catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException) { return 0; }
                // A reader without the right to read the log, which is empty unless it is a plain one. A writer
                // must know, because it deletes an empty log.
                catch (UnauthorizedAccessException) when (_readonly && length == PAGE_SIZE) { return 0; }
                // Opening it tells.
                catch (UnauthorizedAccessException) when (length >= 2 * PAGE_SIZE) { }
                _encryptedLogSeen = true;
            }

            // Encrypted files reserve the first physical page for their salt.
            return length - PAGE_SIZE;
        }

        /// <summary>
        /// Check if file exists (without open it)
        /// </summary>
        public bool Exists()
        {
            return File.Exists(_filename);
        }

        /// <summary>
        /// Delete file (must all stream be closed)
        /// </summary>
        public void Delete()
        {
            File.Delete(_filename);
        }

        /// <summary>
        /// Test if this file are locked by another process
        /// </summary>
        public bool IsLocked() => this.Exists() && FileHelper.IsFileLocked(_filename);

        /// <summary>
        /// Close all stream on end
        /// </summary>
        public bool CloseOnDispose => true;

        public void TrimCapacity(Stream stream)
        {
        }

        public void Dispose()
        {
        }
    }
}
