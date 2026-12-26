using System;
using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Resume an empty encrypted WAL's preamble after the data file authenticated
    /// the password. Never apply this policy to a data file or existing WAL pages.
    /// </summary>
    internal static class EncryptedLogPreamble
    {
        private const int SaltEnd = 1 + ENCRYPTION_SALT_SIZE;
        private const int CheckEnd = AesPreamble.CHECK_START + AesPreamble.CHECK_SIZE;

        /// <summary>Whether a log holds nothing but zeros: a power loss can keep the length of a write without its bytes.</summary>
        internal static bool IsBlank(Stream stream)
        {
            var bytes = new byte[PAGE_SIZE];
            stream.Position = 0;
            for (int count; (count = stream.ReadFully(bytes, 0, bytes.Length)) > 0;)
                for (var i = 0; i < count; i++) if (bytes[i] != 0) return false;
            return true;
        }

        internal static Stream Open(string password, Stream stream)
        {
            void syncFailed() => DiskService.RewriteQuietly(stream, 0, long.MaxValue);
            try
            {
                var blank = IsBlank(stream);
                if (stream.Length >= PAGE_SIZE && !blank)
                {
                    // A plain page can start with the byte that marks an encrypted file, as page 1 or 257 does. The
                    // password decides first: damage to the unused bytes of the preamble does not matter.
                    var plain = HeaderJournal.HoldsPlainPage(stream);
                    try { return new AesStream(password, stream, allowRecovery: false, syncFailed); }
                    catch (LiteException) when (plain) { throw LiteException.FileNotEncrypted(); }
                }

                var bytes = new byte[blank ? 0 : (int)stream.Length];
                stream.Position = 0;
                stream.ReadRequired(bytes, 0, bytes.Length);
                if (bytes.Length != 0 && bytes[0] != 1)
                {
                    Reachability.Sometimes("refusal:encrypted-wal-foreign-preamble");
                    throw LiteException.InvalidDatabase();
                }
                for (var i = SaltEnd; i < bytes.Length; i++)
                    if ((i < AesPreamble.CHECK_START || i >= CheckEnd) && bytes[i] != 0)
                    {
                        Reachability.Sometimes("refusal:encrypted-wal-foreign-preamble");
                        throw LiteException.InvalidDatabase();
                    }

                // No ciphertext payload exists below the hidden-page boundary.
                // Retain every existing salt byte and generate only its suffix.
                var salt = AesStream.NewSalt();
                if (bytes.Length > 1) Buffer.BlockCopy(bytes, 1, salt, 0, Math.Min(salt.Length, bytes.Length - 1));
                byte[] expected;
                using (var template = new MemoryStream())
                {
                    template.WriteByte(1);
                    template.Write(salt, 0, salt.Length);
                    using (var encrypted = new AesStream(password, new NonClosingStream(template), allowRecovery: false)) { }
                    expected = template.ToArray();
                }

                var checkPrefix = 0;
                while (AesPreamble.CHECK_START + checkPrefix < Math.Min(CheckEnd, bytes.Length) &&
                    bytes[AesPreamble.CHECK_START + checkPrefix] == expected[AesPreamble.CHECK_START + checkPrefix])
                    checkPrefix++;
                // A torn append leaves an expected ciphertext prefix, possibly
                // followed by zero extension. Foreign ciphertext fails closed.
                for (var i = AesPreamble.CHECK_START + checkPrefix; i < Math.Min(CheckEnd, bytes.Length); i++)
                    if (bytes[i] != 0)
                    {
                        Reachability.Sometimes("refusal:encrypted-wal-foreign-preamble");
                        throw LiteException.InvalidPassword();
                    }

                if (!stream.CanWrite)
                {
                    stream.Dispose();
                    return new MemoryStream(Array.Empty<byte>(), writable: false);
                }

                if (blank && stream.Length >= PAGE_SIZE)
                {
                    // Only a shorter log can be resumed after the next writes are interrupted.
                    stream.SetLength(0);
                    stream.FlushToDisk();
                }
                if (bytes.Length < SaltEnd)
                {
                    stream.Position = bytes.Length;
                    stream.Write(expected, bytes.Length, SaltEnd - bytes.Length);
                }
                // A later check write must never outlive the salt that decrypts it.
                stream.FlushToDisk();
                var checkPosition = AesPreamble.CHECK_START + checkPrefix;
                if (checkPosition < CheckEnd)
                {
                    stream.Position = checkPosition;
                    stream.Write(expected, checkPosition, CheckEnd - checkPosition);
                }
                // A page-sized preamble must imply a complete password check.
                stream.FlushToDisk();
                stream.Position = PAGE_SIZE - 1;
                stream.WriteByte(0);
                stream.FlushToDisk();
                return new AesStream(password, stream, allowRecovery: false, syncFailed);
            }
            catch (Exception ex)
            {
                // A failed sync here can leave the salt, and frames of an engine that ended without a sync, in the
                // cache only (see DiskService.UnsyncedFiles.cs).
                if (ex is IOException && !(ex is EndOfStreamException) && stream.CanWrite)
                    DiskService.RewriteQuietly(stream, 0, long.MaxValue);
                try { stream.Dispose(); } catch { }
                throw;
            }
        }
    }
}
