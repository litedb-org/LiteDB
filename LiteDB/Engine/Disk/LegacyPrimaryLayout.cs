using System.IO;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal static class LegacyPrimaryLayout
    {
        /// <summary>
        /// Whether this is a 5.x data file that the checkpoint with <paramref name="journal"/> as its header did not write.
        /// </summary>
        internal static bool IsIdentified(Stream primary, BufferSlice header, byte[] journal)
        {
            // Missing modern markers in a damaged header prove nothing. Require
            // the complete legacy header prefix. Version is deliberately not evidence: the
            // unsupported-version controls have real v5 bodies with only that byte changed.
            // No transaction wrote the page, or a rebuild by 5.0.9 to 5.0.17, which leaves the confirmation of its last
            // commit. A data file of v6 has a checksum there, and is not confirmed.
            if (header.ReadString(HeaderPage.P_HEADER_INFO, HeaderPage.HEADER_INFO.Length) != HeaderPage.HEADER_INFO ||
                header.ReadUInt32(BasePage.P_PAGE_ID) != 0 || header[BasePage.P_PAGE_TYPE] != (byte)PageType.Header ||
                header[BasePage.P_PAGE_FORMAT] != PageChecksum.Legacy ||
                (header.ReadUInt32(BasePage.P_TRANSACTION_ID) != uint.MaxValue && !header.ReadBool(BasePage.P_IS_CONFIRMED)))
                return false;
            for (var i = WalChecksum.SaltPosition; i < HeaderPage.P_INVALID_DATAFILE_STATE; i++)
                if (header[i] != 0) return false;
            // A complete header of another database.
            if (header.ReadInt64(HeaderPage.P_CREATION_TIME) !=
                new BufferSlice(journal, 0, PAGE_SIZE).ReadInt64(HeaderPage.P_CREATION_TIME)) return true;

            // The same database, and mostly an older copy of it: every open writes a converted header again before it
            // goes on, so a page of the new format shows that a later write of the header was lost.
            var position = primary.Position;
            try
            {
                var bytes = new byte[PAGE_HEADER_SIZE];
                for (long offset = PAGE_SIZE; offset + PAGE_SIZE <= primary.Length; offset += PAGE_SIZE)
                {
                    primary.Position = offset;
                    primary.ReadRequired(bytes, 0, bytes.Length);
                    if (bytes[BasePage.P_PAGE_FORMAT] == PageChecksum.Checksummed) return false;
                }
                return true;
            }
            finally { primary.Position = position; }
        }
    }
}
