using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Encrypted AES Stream
    /// </summary>
    public partial class AesStream : Stream
    {
        private readonly Aes _aes;
        private readonly ICryptoTransform _encryptor;
        private readonly ICryptoTransform _decryptor;

        private readonly string _name;
        private readonly Stream _stream;
        private readonly CryptoStream _reader;
        private readonly CryptoStream _writer;
        private int _disposed;

        private readonly byte[] _decryptedZeroes = new byte[16];

        private static readonly byte[] _emptyContent = new byte[PAGE_SIZE - 1 - 16]; // 1 for aes indicator + 16 for salt

        private static readonly ArrayPool<byte> _bufferPool = ArrayPool<byte>.Shared;

        public byte[] Salt { get; }

        /// <summary>The stream that holds the encrypted bytes, with the hidden page first.</summary>
        internal Stream Stored => _stream;

        public override bool CanRead => _stream.CanRead;

        public override bool CanSeek => _stream.CanSeek;

        public override bool CanWrite => _stream.CanWrite;

        public override long Length => _stream.Length - PAGE_SIZE;

        public override long Position
        {
            get => _stream.Position - PAGE_SIZE;
            set => this.Seek(value, SeekOrigin.Begin);
        }

        public long StreamPosition => _stream.Position;

        public AesStream(string password, Stream stream, bool allowRecovery = true, Action syncFailed = null)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _name = _stream is FileStream fileStream ? Path.GetFileName(fileStream.Name) : null;
            const int checkBufferSize = 32;
            byte[] checkBuffer = null;
            byte[] msBuffer = null;
            var written = true;

            try
            {
                // engine opens never overwrite existing bytes: a short stream is only accepted as an
                // interrupted creation, which is decided below once its salt is known
                if (!allowRecovery) AesPreamble.EnsureMarker(_stream);
                var isNew = allowRecovery ? _stream.Length < PAGE_SIZE : _stream.Length == 0;
                _stream.Position = 0;
                checkBuffer = _bufferPool.Rent(checkBufferSize);
                msBuffer = _bufferPool.Rent(16);
                // new file? create new salt
                if (isNew)
                {
                    this.Salt = NewSalt();

                    // first byte =1 means this datafile is encrypted. One write: a creation that was killed
                    // between the byte and the salt could not be resumed.
                    var marker = new byte[1 + ENCRYPTION_SALT_SIZE];
                    marker[0] = 1;
                    Buffer.BlockCopy(this.Salt, 0, marker, 1, ENCRYPTION_SALT_SIZE);
                    _stream.Write(marker, 0, marker.Length);
                }
                else
                {
                    this.Salt = new byte[ENCRYPTION_SALT_SIZE];

                    // checks if this datafile are encrypted
                    var isEncrypted = _stream.ReadByte();

                    if (isEncrypted != 1)
                    {
                        throw LiteException.FileNotEncrypted();
                    }

                    _stream.ReadRequired(this.Salt, 0, ENCRYPTION_SALT_SIZE);
                }

                _aes = Aes.Create();
                _aes.Padding = PaddingMode.None;
                _aes.Mode = CipherMode.ECB;

                var pdb = new Rfc2898DeriveBytes(password, this.Salt);

                using (pdb as IDisposable)
                {
                    _aes.Key = pdb.GetBytes(32);
                    _aes.IV = pdb.GetBytes(16);
                }

                _encryptor = _aes.CreateEncryptor();
                _decryptor = _aes.CreateDecryptor();

                _reader = _stream.CanRead ?
                    new CryptoStream(new NonClosingStream(_stream), _decryptor, CryptoStreamMode.Read) :
                    null;

                _writer = _stream.CanWrite ?
                    new CryptoStream(new NonClosingStream(_stream), _encryptor, CryptoStreamMode.Write) :
                    null;

                // set stream to password checking
                _stream.Position = 32;


                if (!isNew && !allowRecovery)
                {
                    isNew = AesPreamble.IsInterruptedCreation(_stream);
                    _stream.Position = 32;
                }
                else if (!isNew)
                {
                    // check whether bytes 32 to 64 is empty. This indicates LiteDb was unable to write encrypted 1s during last attempt.
                    _stream.ReadRequired(checkBuffer, 0, checkBufferSize);
                    isNew = checkBuffer.All(x => x == 0);

                    // reset checkBuffer and stream position
                    Array.Clear(checkBuffer, 0, checkBufferSize);
                    _stream.Position = 32;
                }

                // fill checkBuffer with encrypted 1 to check when open
                if (isNew)
                {
                    checkBuffer.Fill(1, 0, checkBufferSize);

                    _writer.Write(checkBuffer, 0, checkBufferSize);

                    //ensure that the "hidden" page in encrypted files is created correctly
                    _stream.Position = PAGE_SIZE - 1;
                    _stream.WriteByte(0);
                }
                else
                {
                    _reader.ReadRequired(checkBuffer, 0, checkBufferSize);

                    if (!checkBuffer.All(x => x == 1))
                    {
                        throw LiteException.InvalidPassword();
                    }

                    written = _stream.Length < PAGE_SIZE;
                    AesPreamble.CompletePage(_stream);
                }

                _stream.Position = PAGE_SIZE;
                // Only what this constructor wrote. A reader that syncs the writes of another engine takes the error of
                // a failing device, and nobody writes them again (see DiskService.UnsyncedFiles.cs).
                try { if (written) _stream.FlushToDisk(); }
                catch (IOException)
                {
                    // Now, because the cleanup below closes the stream.
                    syncFailed?.Invoke();
                    throw;
                }
                // Rented buffers are not zero-initialized. Derive the blank-page
                // sentinel from exactly one zero ciphertext block.
                Array.Clear(msBuffer, 0, 16);
                using (var ms = new MemoryStream(msBuffer, 0, 16))
                using (var tempStream = new CryptoStream(ms, _decryptor, CryptoStreamMode.Read))
                {
                    tempStream.ReadRequired(_decryptedZeroes, 0, _decryptedZeroes.Length);
                }
            }
            catch
            {
                // Preserve the initialization error while releasing every resource
                // already created, including cipher handles after a bad password.
                this.DisposeResources();
                throw;
            }
            finally
            {
                if (msBuffer != null) _bufferPool.Return(msBuffer, true);
                if (checkBuffer != null) _bufferPool.Return(checkBuffer, true);
            }
        }

        /// <summary>
        /// Decrypt data from Stream
        /// </summary>
        public override int Read(byte[] array, int offset, int count)
        {
            int r;
            try
            {
                ENSURE(this.Position % 16 == 0, "AesRead: position must be AES block aligned. Position={0}, File={1}", this.Position, _name);

                // At the end of the file the CryptoStream decrypts its last block, and every later read returns nothing
                // whatever the position. It also refuses a partial block: never let it see the end.
                count = (int)Math.Max(0, Math.Min(count, (_stream.Length - _stream.Position) & ~15L));

                r = count == 0 ? 0 : _reader.ReadFully(array, offset, count);
                // Or it ends early, which would look like a file that was cut off.
                if (r < count && Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(AesStream));
            }
            catch (Exception ex) when (Volatile.Read(ref _disposed) != 0 && !(ex is ObjectDisposedException))
            {
                // Closed by another thread during the read (DiskReader.Abandon): a CryptoStream then fails with whatever
                // its buffers make of it, not with this exception as a file does.
                throw new ObjectDisposedException(nameof(AesStream), ex);
            }

            // checks if the first 16 bytes of the page in the original stream are zero
            // this should never happen, but if it does, return a blank page
            // the blank page will be skipped by WalIndexService.CheckpointInternal() and WalIndexService.RestoreIndex()
            if (r >= 16 && this.IsBlank(array, offset))
            {
                array.Fill(0, offset, r);
            }

            return r;
        }

        /// <summary>
        /// Encrypt data to Stream
        /// </summary>
        public override void Write(byte[] array, int offset, int count)
        {
            // WAL frames include a block-aligned checksum trailer after the page.
            ENSURE(count % 16 == 0 || count == 1, "buffer size must be AES block aligned");
            ENSURE(this.Position == HeaderPage.P_INVALID_DATAFILE_STATE || this.Position % 16 == 0, "AesWrite: position must be AES block aligned. Position={0}, File={1}", this.Position, _name);

            _writer.Write(array, offset, count);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing || Interlocked.Exchange(ref _disposed, 1) != 0) return;

            var errors = this.DisposeResources();
            if (errors.Count > 0) throw new AggregateException(errors);
        }

        private List<Exception> DisposeResources()
        {
            var cleanup = new TryCatch();
            cleanup.Catch(() => _writer?.Dispose());
            cleanup.Catch(() => _reader?.Dispose());
            cleanup.Catch(() => _encryptor?.Dispose());
            cleanup.Catch(() => _decryptor?.Dispose());
            cleanup.Catch(() => _aes?.Dispose());
            cleanup.Catch(() => _stream.Dispose());
            return cleanup.Exceptions;
        }

        /// <summary>
        /// Get new salt for encryption
        /// </summary>
        public static byte[] NewSalt()
        {
            var salt = new byte[ENCRYPTION_SALT_SIZE];

            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(salt);
            }

            return salt;
        }

        // Encrypted page writes are complete blocks; preserve durable flush requests at the file boundary.
        internal void FlushToDisk() => _stream.FlushToDisk();

        /// <summary>See <see cref="ConcurrentStream.Reserve"/>. The first page of the stream holds the salt.</summary>
        internal void Reserve(long[] positions)
        {
            if (_stream is ConcurrentStream caller) caller.Reserve(Array.ConvertAll(positions, x => checked(x + PAGE_SIZE)));
        }

        public override void Flush()
        {
            _stream.Flush();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long position;
            switch (origin)
            {
                case SeekOrigin.Begin: position = offset; break;
                case SeekOrigin.Current: position = checked(this.Position + offset); break;
                case SeekOrigin.End: position = checked(this.Length + offset); break;
                default: throw new ArgumentException("Invalid seek origin.", nameof(origin));
            }

            if (position < 0) throw new IOException("Cannot seek before the beginning of the encrypted data.");

            return _stream.Seek(checked(position + PAGE_SIZE), SeekOrigin.Begin) - PAGE_SIZE;
        }

        public override void SetLength(long value)
        {
            _stream.SetLength(value + PAGE_SIZE);
        }

        internal unsafe bool IsBlank(byte[] array, int offset)
        {
            fixed (byte* arrayPtr = array)
            fixed (void* vPtr = _decryptedZeroes)
            {
                ulong* ptr = (ulong*)(arrayPtr + offset);
                ulong* zeroptr = (ulong*)vPtr;

                return *ptr == *zeroptr && *(ptr + 1) == *(zeroptr + 1);
            }
        }
    }
}
