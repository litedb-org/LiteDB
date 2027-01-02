using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LiteDB.Utils;
using static LiteDB.Constants;
namespace LiteDB.Engine
{
    /// <summary>
    /// Implement custom fast/in memory mapped disk access
    /// [ThreadSafe]
    /// </summary>
    internal partial class DiskService : IDisposable
    {
        private readonly MemoryCache _cache;
        private readonly EngineState _state;
        private readonly bool _readOnly;
        private readonly bool _readOnlyStorage;
        private readonly bool _callerData;
        private readonly ICoordinationSignals _signals;
        private readonly bool _sharedMode;
        private readonly Action<int> _durableCommitPublication;
        internal bool CompactStorage { get; }

        /// <summary>The connection asked for read-only access; its files are open for reading only.</summary>
        internal bool IsReadOnly => _readOnly;

        /// <summary>See <see cref="EngineSettings.LogIsVolatile"/>.</summary>
        internal bool LogIsVolatile { get; }

        private IStreamFactory _dataFactory;
        private readonly IStreamFactory _logFactory;

        /// <summary><see cref="FileStreamFactory.HoldReadLocks"/> for the data file and the WAL.</summary>
        internal bool HoldReadLocks(bool hold) =>
            (!(_dataFactory is FileStreamFactory data) || data.HoldReadLocks(hold)) & ((ChecksummedWalFactory)_logFactory).HoldReadLocks(hold);

        private StreamPool _dataPool;
        private readonly StreamPool _logPool;
        private readonly Lazy<Stream> _writer;
        // Starts Linux writeback of checkpoint copies early; every data barrier is unchanged.
        private readonly WritebackHint _dataWriteback = new WritebackHint();

        private long _dataLength;
        private long _logLength;
        private long _dataTrailingLength;
        private long _logTrailingLength;
        private int _disposed;

        private static readonly ArrayPool<byte> _bufferPool = ArrayPool<byte>.Shared;

        public DiskService(
            EngineSettings settings,
            EngineState state,
            int[] memorySegmentSizes)
        {
            if (!Enum.IsDefined(typeof(CompactStorageMode), settings.CompactStorage))
            {
                throw new ArgumentOutOfRangeException(nameof(settings.CompactStorage));
            }

            _cache = new MemoryCache(memorySegmentSizes, settings.GetCacheSize());
            _state = state;
            _readOnly = settings.ReadOnly;
            _readOnlyStorage = settings.ReadOnlyStorage && !settings.ReadOnly;
            _durableCommits = settings.DurableCommits;
            _checkpointSyncs = settings.EffectiveCheckpointSyncs();
            _sharedDurability = settings.SharedDurability;
            LogIsVolatile = settings.LogIsVolatile;
            _callerData = settings.DataStream != null;
            _logMayBuffer = settings.LogStream != null && !(settings.LogStream is MemoryStream);
            _signals = settings.CoordinationSignals;
            _sharedMode = settings.SharedMode;
            _durableCommitPublication = settings.DurableCommitPublication;

            try
            {
                _dataFactory = settings.CreateDataFactory();
                _logFactory = new ChecksummedWalFactory(settings.CreateLogFactory(), _checksums);
                _logDirectorySynced = !((ChecksummedWalFactory)_logFactory).IsFile;

                _dataPool = new StreamPool(_dataFactory, false);
                _logPool = new StreamPool(_logFactory, true);
                _writer = _logPool.Writer;

                var dataLength = _dataFactory.GetLength();
                var isNew = dataLength == 0L;

                if (isNew)
                {
                    if (settings.ExistingFileOnly)
                        throw new FileNotFoundException("The database file is missing or empty.", settings.Filename);
                    settings.RequireLogName();
                    if (settings.ReadOnly)
                    {
                        // Open missing sources only to preserve the underlying path error.
                        // Never initialize an empty file or caller-owned stream in read-only mode.
                        if (_dataFactory is FileStreamFactory && !_dataFactory.Exists())
                        {
                            using (var source = _dataFactory.GetStream(false, false)) { }
                        }
                        throw new LiteException(LiteException.INVALID_DATABASE,
                            "Database '{0}' is empty and cannot be initialized in read-only mode.",
                            settings.Filename ?? _dataFactory.Name);
                    }
                    if (!settings.RebuildCandidate) this.RefuseOrphanedWal();
                    LOG($"creating new database: '{Path.GetFileName(_dataFactory.Name)}'", "DISK");

                    ValidateInitialSize(settings);
                    using var structural = new StructuralScope(_signals);
                    var caller = settings.DataStream?.CanWrite == true ? settings.DataStream : null;
                    var before = caller?.Length ?? 0; // more than 0 when an encrypted creation was interrupted
                    try
                    {
                        if (_dataFactory.Exists()) ResumeEncryptedCreation(_dataPool.Writer.Value);
                        this.Initialize(_dataPool.Writer.Value, settings.Collation, settings.InitialSize,
                            settings.CompactStorage == CompactStorageMode.Auto);
                    }
                    catch when (caller != null)
                    {
                        // Part of a first page would never open again, and a salt page only with this password.
                        try { if (caller.Length > before) caller.SetLength(before); } catch (Exception) { }
                        throw;
                    }
                    dataLength = _dataFactory.GetLength();
                }

                if (dataLength < PAGE_SIZE) throw LiteException.InvalidDatabase();
                if (!isNew) this.ExpectUnsyncedHeader(this.ValidateExistingData());
                // Compact writes first promote the file format, which storage that cannot be written cannot take.
                CompactStorage = settings.CompactStorage != CompactStorageMode.Legacy && !_readOnlyStorage;

                if (settings.ReadOnly == false)
                {
                    _ = _dataPool.Writer.Value.CanRead;
                }

                _dataTrailingLength = dataLength % PAGE_SIZE;
                _dataLength = dataLength - _dataTrailingLength - PAGE_SIZE;

                if (_logFactory.Exists())
                {
                    var logLength = _logFactory.GetLength();
                    _logTrailingLength = ((ChecksummedWalFactory)_logFactory).TrailingBytes;
                    _logLength = logLength - logLength % PAGE_SIZE - PAGE_SIZE;
                }
                else
                {
                    _logLength = -PAGE_SIZE;
                }
            }
            catch
            {
                TryDispose(_dataPool);
                TryDispose(_logPool);
                TryDispose(_dataFactory);
                TryDispose(_logFactory);
                TryDispose(_cache);
                throw;
            }
        }

        /// <summary>
        /// Unix: a log that 5.x left behind can be readable for more accounts than the data file. Called once recovery
        /// has accepted the log: a refused open leaves its rights as they are.
        /// </summary>
        internal void NarrowLogRights()
        {
            if (((ChecksummedWalFactory)_logFactory).Inner is FileStreamFactory log && _dataFactory is FileStreamFactory data && !_readOnly && !_readOnlyStorage)
                LiteDB.Client.Shared.DatabaseFileRights.Narrow(log.Filename, data.Filename);
        }

        // A grouped confirmation is intentionally withheld from mapped readers until
        // its ticket has crossed the device barrier.  The callback is a no-op for
        // engines without a mapped participant.
        internal void PublishDurableCommit(int version)
        {
            if (_durableCommitPublication == null) return;
            _state.Validate();
            if (!this.IsLogFlushDurable)
            {
                // Opted out and nothing else: the writer may repair this fence itself (Q1).
                if (this.OnlyOptedOut && _signals is IOptOutRepairSignals repairable)
                {
                    this.OptedOutFence = true;
                    repairable.FenceOptedOut();
                }
                else (_signals as IWriteAdmissionSignals)?.FenceUncertain();
                return;
            }
            _durableCommitPublication(Math.Min(version, this.CommitReadVersionLimit));
        }

        /// <summary>
        /// Get memory cache instance
        /// </summary>
        public MemoryCache Cache => _cache;

        /// <summary>
        /// Get a new instance for read data/log pages. This instance are not thread-safe - must request 1 per thread (used in Transaction)
        /// </summary>
        public DiskReader GetReader()
        {
            return new DiskReader(_state, _cache, _dataPool, _logPool, ChecksumsEnabled ? _dataChecksums : null);
        }

        /// <summary>
        /// This method calculates the maximum number of items (documents or IndexNodes) that this database can have.
        /// The result is used to prevent infinite loops in case of problems with pointers
        /// Each page support max of 255 items. Use 10 pages offset (avoid empty disk)
        /// </summary>
        public uint MAX_ITEMS_COUNT => GetMaxItemsCount(_dataLength + _logLength);

        internal static uint GetMaxItemsCount(long size) => (uint)Math.Min(uint.MaxValue, (size / PAGE_SIZE + 10) * byte.MaxValue);

        /// <summary>
        /// When a page are requested as Writable but not saved in disk, must be discard before release
        /// </summary>
        public void DiscardDirtyPages(IEnumerable<PageBuffer> pages)
        {
            // only for ROLLBACK action
            foreach (var page in pages)
            {
                // complete discard page and content
                _cache.DiscardPage(page);
            }
        }

        /// <summary>
        /// Discard pages that contains valid data and was not modified
        /// </summary>
        public void DiscardCleanPages(IEnumerable<PageBuffer> pages)
        {
            foreach (var page in pages) this.DiscardCleanPage(page);
        }

        internal void DiscardCleanPage(PageBuffer page)
        {
            // if page was not modified, try move to readable list
            if (_cache.TryMoveToReadable(page) == false)
            {
                // if already in readable list, just discard
                _cache.DiscardPage(page);
            }
        }

        /// <summary>
        /// Request for a empty, writable non-linked page.
        /// </summary>
        public PageBuffer NewPage()
        {
            return _cache.NewPage();
        }

        /// <summary>
        /// Get file length based on data/log length variables (no direct on disk)
        /// </summary>
        public long GetFileLength(FileOrigin origin)
        {
            if (origin == FileOrigin.Log)
            {
                return _logLength + PAGE_SIZE;
            }
            else
            {
                return _dataLength + PAGE_SIZE;
            }
        }

        /// <summary>
        /// Mark the header for recovery during error-close, before disposing
        /// the data writer and its factory (which may own a shared stream).
        /// </summary>
        internal void MarkAsInvalidState()
        {
            // Never ended: after error-close no client may open a direct snapshot. The one-file table checks that this
            // engine still has the write turn and closes itself to new snapshots, then it throws the error of the stop.
            try { _signals?.StructuralBegin(); }
            catch (Exception ex) when (ReferenceEquals(ex, _state.Failure)) { }
            FileHelper.TryExec(60, () =>
            {
                var stream = _dataPool.Writer.Value;
                var buffer = _bufferPool.Rent(PAGE_SIZE);
                try
                {
                    stream.Position = 0;
                    var offset = 0;
                    while (offset < PAGE_SIZE)
                    {
                        var read = stream.Read(buffer, offset, PAGE_SIZE - offset);
                        if (read == 0) throw new EndOfStreamException("Cannot mark an incomplete database header");
                        offset += read;
                    }
                    this.MarkHeaderInvalid(new BufferSlice(buffer, 0, PAGE_SIZE));
                    stream.Position = 0;
                    stream.Write(buffer, 0, PAGE_SIZE);
                    SyncPublishedHeader(stream);
                }
                finally
                {
                    _bufferPool.Return(buffer, true);
                }
            });
        }

        #region Sync Read/Write operations

        /// <summary>
        /// Experimental coordinator: the WAL frames from <paramref name="from"/> to the
        /// current physical end, validated as <see cref="ReadFull"/> validates them.
        /// </summary>
        internal IEnumerable<PageBuffer> ReadLogFrom(long from)
        {
            if (!ChecksumsEnabled || !_logFactory.Exists()) yield break;
            var length = _logFactory.GetLength();
            if (length <= from) yield break;
            var reader = (ChecksummedWalStream)_logPool.Rent();
            try
            {
                foreach (var page in WalRetirementReader.Read(reader.RawStream, _checksums, length, null, from))
                    yield return page;
            }
            finally { _logPool.Return(reader); }
        }

        /// <summary>
        /// Read all database pages inside file with no cache using. PageBuffers dont need to be Released
        /// </summary>
        public IEnumerable<PageBuffer> ReadFull(FileOrigin origin)
        {
            if (this.GetFileLength(origin) == 0) yield break;
            if (origin == FileOrigin.Log && ChecksumsEnabled)
            {
                var reader = (ChecksummedWalStream)_logPool.Rent();
                try
                {
                    foreach (var page in WalRetirementReader.Read(reader.RawStream, _checksums, GetFileLength(origin)))
                        yield return page;
                }
                finally { _logPool.Return(reader); }
                yield break;
            }
            // do not use MemoryCache factory - reuse same buffer array (one page per time)
            // do not use BufferPool because header page can't be shared (byte[] is used inside page return)
            var buffer = new byte[PAGE_SIZE];

            var pool = origin == FileOrigin.Log ? _logPool : _dataPool;
            var stream = pool.Rent();

            try
            {
                // get length before starts (avoid grow during loop)
                var length = this.GetFileLength(origin);

                stream.Position = 0;

                while (stream.Position < length)
                {
                    var position = stream.Position;

                    var bytesRead = stream.ReadFully(buffer, 0, PAGE_SIZE);

                    if (bytesRead != PAGE_SIZE && origin == FileOrigin.Log && ChecksumsEnabled)
                        throw new PageChecksumException(origin, position);
                    ENSURE(bytesRead == PAGE_SIZE, "ReadFull must read PAGE_SIZE bytes [{0}]", bytesRead);
                    this.ReadRecoveredHeader(buffer, position, origin);
                    if (origin == FileOrigin.Data && ChecksumsEnabled)
                        _dataChecksums.Validate(new BufferSlice(buffer, 0, PAGE_SIZE), position);

                    yield return new PageBuffer(buffer, 0, 0)
                    {
                        Position = position,
                        Origin = origin,
                        WalFrame = origin == FileOrigin.Log ? ((ChecksummedWalStream)stream).LastFrame : default,
                        ShareCounter = 0
                    };
                }
            }
            finally
            {
                pool.Return(stream);
            }
        }

        /// <summary>
        /// Write pages DIRECT in disk. This pages are not cached and are not shared - WORKS FOR DATA FILE ONLY
        /// </summary>
        public void WriteDataDisk(IEnumerable<PageBuffer> pages, bool publishGeneration = false)
        {
            var stream = _dataPool.Writer.Value;
            using (UninterruptedLock.Enter(stream))
            {
                if (publishGeneration) this.CopyGeneration(stream, pages);
                else this.WriteDataPages(stream, pages);

                this.CrashPoint("checkpoint-before-data-flush");
                SyncPublishedHeader(stream);
                this.CrashPoint("checkpoint-after-data-flush");
                this.CheckpointStage("data-flushed");
            }
        }

        /// <summary>Caller holds the data writer lock.</summary>
        private void WriteDataPages(Stream stream, IEnumerable<PageBuffer> pages)
        {
            foreach (var page in pages)
            {
                ENSURE(page.ShareCounter == 0, "this page can't be shared to use sync operation - do not use cached pages");

                _dataLength = Math.Max(_dataLength, page.Position);

                stream.Position = page.Position;

#if DEBUG || TESTING
                Reachability.FaultPoint("SimulateDataWriteFail");
                _state.SimulateDataWriteFail?.Invoke(page);
#endif

                this.CrashPoint("checkpoint-before-page-write");
                this.PreserveFileVersion(page);
                this.StampDataPage(page);
                stream.Write(page.Array, page.Offset, PAGE_SIZE);
                _dataWriteback.Written(stream, PAGE_SIZE);
                this.CrashPoint("checkpoint-after-page-write");
                this.CheckpointStage("data-page");
            }
        }

        /// <summary>
        /// Set new length for file in sync mode. Queue must be empty before set length
        /// </summary>
        public void SetLength(long length, FileOrigin origin)
        {
            var stream = origin == FileOrigin.Log ? _logPool.Writer : _dataPool.Writer;

            if (origin == FileOrigin.Log)
            {
                Interlocked.Exchange(ref _logLength, length - PAGE_SIZE);
                this.LogCut(length);
                if (length == 0)
                {
                    _freeLogPositions.Clear();
                    _lastLogPositions.Clear();
                    _lastWalTransactionID = 0;
                }
            }
            else
            {
                Interlocked.Exchange(ref _dataLength, length - PAGE_SIZE);
            }

            stream.Value.SetLength(length);

            if (origin == FileOrigin.Log)
            {
                _logFactory.TrimCapacity(stream.Value);
            }
        }

        /// <summary>
        /// Get file name (or Stream name)
        /// </summary>
        public string GetName(FileOrigin origin)
        {
            return origin == FileOrigin.Data ? _dataFactory.Name : _logFactory.Name;
        }

        #endregion

    }
}
