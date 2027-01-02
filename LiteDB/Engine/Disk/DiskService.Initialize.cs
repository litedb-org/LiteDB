using System;
using System.IO;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        /// <summary>
        /// Refuse the size of a new database before anything is written: the first page of an encrypted file
        /// stayed behind and refused every other password. An empty file can stay.
        /// </summary>
        private static void ValidateInitialSize(EngineSettings settings)
        {
            if (settings.InitialSize <= 0) return;
            if (settings.Password != null) throw LiteException.InitialSizeCryptoNotSupported();
            if (settings.InitialSize % PAGE_SIZE != 0) throw LiteException.InvalidInitialSize();
        }

        /// <summary>
        /// Create a new empty database (use synced mode)
        /// </summary>
        private void Initialize(Stream stream, Collation collation, long initialSize, bool compactByDefault)
        {
            var buffer = new PageBuffer(new byte[PAGE_SIZE], 0, 0);
            var header = new HeaderPage(buffer, 0);

            if (compactByDefault)
            {
                header.EnsureVersion(HeaderPage.COMPACT_FILE_VERSION);
            }

            header.Pragmas.Set(Pragmas.COLLATION, (collation ?? Collation.Default).ToString(), false);
            header.UpdateBuffer();
            _checksums.Reset(Guid.NewGuid().ToByteArray());
            FileVersion = header.FileVersion;
            this.StampDataPage(buffer);
            stream.Write(buffer.Array, buffer.Offset, PAGE_SIZE);

            if (initialSize > 0)
            {
                stream.SetLength(initialSize);
            }

            this.SyncCreation(stream);
            _sharedDurability?.KeepHeader(_checksums.HeaderSalt);
        }
    }
}
