using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Simple Stream disk implementation of disk factory - used for Memory/Temp database
    /// [ThreadSafe]
    /// </summary>
    internal class StreamFactory : IStreamFactory
    {
        private readonly Stream _stream;
        private readonly string _password;
        private readonly bool _ownsStream;
        private readonly bool _isLog;
        private readonly bool _scratch;
        // Shared by this factory's wrappers (a MemoryStream holds nothing): what the stream may still
        // hold for a writer. Per factory, so an engine reopened over the same stream starts clean.
        private readonly HeldWrites _held;
        private int _disposed;

        // The open engines that sort in a caller's stream: nothing else protects it from being emptied under one.
        // Weak, because an engine that was dropped without Dispose uses nothing any more.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Stream, SortUsers> _sortUsers =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Stream, SortUsers>();
        private readonly SortUsers _users;

        private sealed class SortUsers
        {
            private readonly List<WeakReference<StreamFactory>> _factories = new List<WeakReference<StreamFactory>>();

            // Under the lock of this instance.
            public void Remove(StreamFactory factory) =>
                _factories.RemoveAll(entry => !entry.TryGetTarget(out var other) || ReferenceEquals(other, factory));

            public void Add(StreamFactory factory) => _factories.Add(new WeakReference<StreamFactory>(factory));

            public bool HasOther(StreamFactory factory) =>
                _factories.Exists(entry => entry.TryGetTarget(out var other) && !ReferenceEquals(other, factory));
        }

        public StreamFactory(Stream stream, string password, bool ownsStream = false, bool isLog = false, bool scratch = false)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _password = password;
            _ownsStream = ownsStream;
            _isLog = isLog;
            _scratch = scratch;
            if (scratch)
            {
                _users = _sortUsers.GetOrCreateValue(stream);
                using (UninterruptedLock.Enter(_users)) _users.Add(this);
            }
            _held = stream is MemoryStream ? null : new HeldWrites(isLog ? FileOrigin.Log : FileOrigin.Data);
        }

        /// <summary>
        /// Stream has no name (use stream type)
        /// </summary>
        public string Name => _stream is MemoryStream ? ":memory:" : _stream is TempStream ? ":temp:" : ":stream:";

        /// <summary>
        /// Use ConcurrentStream wrapper to support multi thread in same Stream (using lock control)
        /// </summary>
        public Stream GetStream(bool canWrite, bool sequencial, bool validationOnly = false)
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(StreamFactory));

            if (validationOnly && canWrite) throw new ArgumentException("Validation streams must be read-only.");

            // The factory owns the shared base stream; wrappers only own themselves.
            if (_password == null)
            {
                var reader = new ConcurrentStream(_stream, canWrite, true, _held);
                return validationOnly ? new ValidationReadStream(reader) : (Stream)reader;
            }
            else
            {
                Stream stream = new ConcurrentStream(_stream, canWrite, true, _held);
                if (validationOnly) stream = new ValidationReadStream(stream);
                if (_isLog) return EncryptedLogPreamble.Open(_password, stream, this.Name);
                try { return new AesStream(_password, stream, allowRecovery: false); }
                catch (LiteException error) when (_scratch && canWrite)
                {
                    if (!this.TryStartOver(out var cause))
                        throw new LiteException(error.ErrorCode, error,
                            "The sort stream holds old content that this password does not open, and it cannot be emptied: {0}", cause.Message);
                    return new AesStream(_password, new ConcurrentStream(_stream, canWrite, true, _held), allowRecovery: false);
                }
            }
        }

        /// <summary>
        /// Empty a caller's sort stream that this password does not open: it outlives a password change, and nobody
        /// needs what it holds. Fails when the stream cannot be resized.
        /// </summary>
        private bool TryStartOver(out Exception cause)
        {
            cause = null;
            using var users = UninterruptedLock.Enter(_users);
            if (_users.HasOther(this))
            {
                cause = new IOException("Another open engine has the same TempStream.");
                return false;
            }
            try
            {
                using (var old = new ConcurrentStream(_stream, true, true, _held)) old.SetLength(0);
                return true;
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is IOException)
            {
                cause = ex;
                return false;
            }
        }

        /// <summary>
        /// Get the logical stream length without modifying the stream.
        /// </summary>
        public long GetLength()
        {
            using (UninterruptedLock.Enter(_stream))
            {
                _held?.WriteOn(_stream, this);
                var length = _stream.Length;

                if (_password == null || length == 0)
                {
                    return length;
                }

                // A partial encrypted preamble is treated as an interrupted creation.
                // Preserve the caller's position while checking its marker byte.
                if (length < PAGE_SIZE && _stream.CanRead && _stream.CanSeek)
                {
                    var position = _stream.Position;
                    try
                    {
                        if (_isLog)
                        {
                            using (var reader = EncryptedLogPreamble.Open(_password, new ConcurrentStream(_stream, false, true, _held), this.Name))
                                return reader.Length;
                        }
                        _stream.Position = 0;
                        return _stream.ReadByte() == 1 ? 0 : length;
                    }
                    finally
                    {
                        _stream.Position = position;
                    }
                }

                // Encrypted streams reserve the first physical page for their salt.
                return length >= PAGE_SIZE ? length - PAGE_SIZE : length;
            }
        }

        /// <summary>
        /// Check if file exists based on stream length
        /// </summary>
        public bool Exists()
        {
            // Under the wrappers' lock: a buffering stream's length query writes on what it holds.
            using (UninterruptedLock.Enter(_stream))
            {
                _held?.WriteOn(_stream, this);
                return _stream.Length > 0;
            }
        }

        /// <summary>
        /// There is no delete method in Stream factory
        /// </summary>
        public void Delete()
        {
        }

        /// <summary>
        /// Test if this file are locked by another process (there is no way to test when Stream only)
        /// </summary>
        public bool IsLocked() => false;

        /// <summary>
        /// Wrappers are always disposed. Caller-owned base streams are protected
        /// by ConcurrentStream's leave-open mode.
        /// </summary>
        public bool CloseOnDispose => true;

        public void TrimCapacity(Stream stream)
        {
            if (!_ownsStream) return;

            // Capacity changes must use the same monitor as ConcurrentStream
            // readers, including when TempStream still stores data in memory.
            using (UninterruptedLock.Enter(_stream))
            {
                if (_stream is MemoryStream memory)
                {
                    memory.Capacity = checked((int)memory.Length);
                }
                else if (_stream is TempStream temp)
                {
                    temp.TrimCapacity();
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (_users != null)
                using (UninterruptedLock.Enter(_users)) _users.Remove(this);

            if (_ownsStream) _stream.Dispose();
        }
    }
}
