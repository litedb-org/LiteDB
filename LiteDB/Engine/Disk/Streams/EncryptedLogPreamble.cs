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

        /// <param name="name">The log as the error names it.</param>
        internal static Stream Open(string password, Stream stream, string name)
        {
            try { return Open(password, stream); }
            catch (LiteException ex) when (ex.ErrorCode == LiteException.INVALID_PASSWORD ||
                ex.ErrorCode == LiteException.NOT_ENCRYPTED || ex.ErrorCode == LiteException.INVALID_DATABASE)
            {
                throw new LiteException(ex.ErrorCode, ex,
                    "The log '{0}' cannot be opened: {1} If the password opens the data file, the first page of the log is " +
                    "damaged or the log belongs to another database. It can hold committed changes, so keep both.", name, ex.Message);
            }
        }

        private static Stream Open(string password, Stream stream)
        {
            try
            {
                if (stream.Length > PAGE_SIZE) return new AesStream(password, stream, allowRecovery: false);

                var bytes = new byte[(int)stream.Length];
                stream.Position = 0;
                stream.ReadRequired(bytes, 0, bytes.Length);
                // A power loss can keep the length of the first write without its bytes.
                if (Array.TrueForAll(bytes, x => x == 0)) bytes = Array.Empty<byte>();
                if (bytes.Length == PAGE_SIZE) return new AesStream(password, stream, allowRecovery: false);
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
                return new AesStream(password, stream, allowRecovery: false);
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
