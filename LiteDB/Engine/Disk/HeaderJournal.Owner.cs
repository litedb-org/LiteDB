using System;
using System.IO;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal sealed partial class HeaderJournal
    {
        private const int AES_BLOCK = 16;
        private const int SECTOR = 512;

        /// <summary>
        /// Whether these legacy records would replace the first page of another file, or of another copy of
        /// this one. A header that names no database was torn while it was written: only the records have it.
        /// </summary>
        internal bool IsOfAnotherFile(byte[] primary, Stream log)
        {
            if (HasEncryptedPreamble(primary) || FileReaderV7.IsVersion(primary)) return true;
            var page = new BufferSlice(primary, 0, PAGE_SIZE);
            if (page.ReadString(HeaderPage.P_HEADER_INFO, HeaderPage.HEADER_INFO.Length) != HeaderPage.HEADER_INFO) return false;
            var own = new BufferSlice(Header, 0, PAGE_SIZE);
            var created = page.ReadInt64(HeaderPage.P_CREATION_TIME);
            var torn = created != own.ReadInt64(HeaderPage.P_CREATION_TIME);
            if (torn && !(log is AesStream && IsGarbage(created))) return true;

            // A checkpoint of the log, by this engine or a released one, copies a header of the log.
            if (!ConfirmsLegacyBackup || FooterBytes == 0) return !this.IsHeaderOfLog(primary, log, torn);
            // Only the write of the converted header can have come after these records.
            if (this.HeaderWriteBegan(primary)) return !torn && page.ReadUInt32(HeaderPage.P_LAST_PAGE_ID) != own.ReadUInt32(HeaderPage.P_LAST_PAGE_ID);
            // Before it, the pages are equal.
            return this.KnownBytes(primary).Contains(false);
        }

        // An AES block that was torn while it was written decrypts to garbage. No clock gives such a creation time.
        private static bool IsGarbage(long created) =>
            created < new DateTime(2000, 1, 1).Ticks || created >= new DateTime(2200, 1, 1).Ticks;

        // The conversion changes only these bytes, besides the checksum in the place of the transaction ID. They
        // include the damage mark, which a released engine can set. That engine also copies the fields of the records.
        private static bool IsChangedByConversion(int position) => position == HeaderPage.P_FILE_VERSION ||
            (position >= WalChecksum.SaltPosition && position <= HeaderPage.P_INVALID_DATAFILE_STATE);

        private bool HeaderWriteBegan(byte[] primary)
        {
            if (primary[BasePage.P_PAGE_FORMAT] != Header[BasePage.P_PAGE_FORMAT]) return true;
            // A copy that got its first vector has another released version. The conversion does not write that one.
            var version = primary[HeaderPage.P_FILE_VERSION];
            if (version != Header[HeaderPage.P_FILE_VERSION]) return version >= HeaderPage.CHECKSUM_FILE_VERSION;
            for (var i = WalChecksum.SaltPosition; i < HeaderPage.P_INVALID_DATAFILE_STATE; i++)
                if (primary[i] != Header[i] && (i < P_MAGIC || i >= P_BODY_CRC + 4)) return true;
            return false;
        }

        /// <summary>
        /// The bytes that do not show another copy: equal to the records, changed by the conversion, or in a blank sector,
        /// which a torn write can leave. The first sector has the size of the collection list, so a header with fewer
        /// collections differs there.
        /// </summary>
        private bool[] KnownBytes(byte[] primary)
        {
            var known = new bool[PAGE_SIZE];
            // The fields before the signature name no copy.
            for (var i = 0; i < PAGE_SIZE; i++)
                known[i] = i < HeaderPage.P_HEADER_INFO || IsChangedByConversion(i) || primary[i] == Header[i];
            for (var sector = SECTOR; sector < PAGE_SIZE; sector += SECTOR)
                if (new BufferSlice(primary, sector, SECTOR).All(0))
                    for (var i = sector; i < sector + SECTOR; i++) known[i] = true;
            return known;
        }

        /// <summary>
        /// Whether every byte of this header is from the records or from a header in the log, as a write of one over
        /// another leaves it, also a torn one. A torn write can also leave AES blocks of garbage.
        /// </summary>
        private bool IsHeaderOfLog(byte[] primary, Stream log, bool torn)
        {
            var known = this.KnownBytes(primary);
            var bytes = new byte[PAGE_SIZE];
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            for (var position = 0L; position + PAGE_SIZE <= log.Length && known.Contains(false); position += PAGE_SIZE)
            {
                log.Position = position;
                log.ReadRequired(bytes, 0, bytes.Length);
                if (page.ReadUInt32(BasePage.P_PAGE_ID) != 0 || bytes[BasePage.P_PAGE_TYPE] != (byte)PageType.Header) continue;
                for (var i = 0; i < PAGE_SIZE; i++) known[i] |= primary[i] == bytes[i];
            }

            var other = Enumerable.Range(0, PAGE_SIZE / AES_BLOCK).Where(x => !known.Skip(x * AES_BLOCK).Take(AES_BLOCK).All(y => y)).ToList();
            return other.Count == 0 || (log is AesStream && other.Contains(HeaderPage.P_CREATION_TIME / AES_BLOCK) == torn &&
                other.All(x => IsGarbageBlock(primary, Header, x)));
        }

        // More than one write can tear. Garbage has next to nothing in common with the block before, unlike the names
        // and numbers of another copy. The block with the end of the signature is intact.
        private static bool IsGarbageBlock(byte[] primary, byte[] header, int block)
        {
            if (block <= HeaderPage.P_FILE_VERSION / AES_BLOCK) return false;
            var changed = 0;
            var high = 0;
            for (var i = block * AES_BLOCK; i < (block + 1) * AES_BLOCK; i++)
            {
                if (primary[i] != header[i]) changed++;
                if (primary[i] >= 0x80) high++;
            }
            return changed >= 12 && high >= 3;
        }
    }
}
