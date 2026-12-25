using System.IO;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal sealed partial class HeaderJournal
    {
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
            if (page.ReadInt64(HeaderPage.P_CREATION_TIME) != own.ReadInt64(HeaderPage.P_CREATION_TIME)) return true;
            // The footer of a checkpoint has the header from before it. The log's header can be in place already.
            if (!ConfirmsLegacyBackup) return false;
            // Only the write of the converted header can have come after these records. Before it, the pages are equal.
            if (FooterBytes != 0 && !this.HeaderWriteBegan(primary)) return !this.HasSameContent(primary);
            var lastPageID = page.ReadUInt32(HeaderPage.P_LAST_PAGE_ID);
            // A released engine can have appended commits, and its checkpoint can have copied one of their headers.
            return lastPageID != own.ReadUInt32(HeaderPage.P_LAST_PAGE_ID) && (FooterBytes != 0 || !this.IsCommittedBehind(log, lastPageID));
        }

        // The conversion changes only these bytes, besides the checksum in the place of the transaction ID.
        // They include the file's damage mark, which a released engine can set.
        private static bool IsChangedByConversion(int position) => position == BasePage.P_PAGE_FORMAT ||
            position == HeaderPage.P_FILE_VERSION || (position >= WalChecksum.SaltPosition && position <= HeaderPage.P_INVALID_DATAFILE_STATE);

        // A released engine copies its log's pages with their record fields.
        private static bool IsRecordField(int position) =>
            (position >= BasePage.P_TRANSACTION_ID && position <= BasePage.P_IS_CONFIRMED) ||
            (position >= P_MAGIC && position < P_BODY_CRC + 4) || position == HeaderPage.P_INVALID_DATAFILE_STATE;

        private bool HeaderWriteBegan(byte[] primary)
        {
            for (var i = 0; i < PAGE_SIZE; i++)
                if (primary[i] != Header[i] && IsChangedByConversion(i) && !IsRecordField(i)) return true;
            return false;
        }

        // The fields before these name no copy. They include the first AES block, which a torn write can leave as garbage
        // while the rest of the page is still the old one. In every other block, garbage also changes the bytes above.
        private bool HasSameContent(byte[] primary)
        {
            for (var i = HeaderPage.P_HEADER_INFO; i < PAGE_SIZE; i++)
                if (primary[i] != Header[i] && !IsChangedByConversion(i) && !IsRecordField(i)) return false;
            return true;
        }

        private bool IsCommittedBehind(Stream log, uint lastPageID)
        {
            var bytes = new byte[PAGE_SIZE];
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            for (var position = Position + Size; position + PAGE_SIZE <= log.Length; position += PAGE_SIZE)
            {
                log.Position = position;
                log.ReadRequired(bytes, 0, bytes.Length);
                if (page.ReadUInt32(BasePage.P_PAGE_ID) == 0 && bytes[BasePage.P_PAGE_TYPE] == (byte)PageType.Header &&
                    page.ReadUInt32(HeaderPage.P_LAST_PAGE_ID) == lastPageID) return true;
            }
            return false;
        }
    }
}
