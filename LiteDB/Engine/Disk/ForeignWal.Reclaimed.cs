using System.Collections.Generic;
using System.IO;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal static partial class ForeignWal
    {
        /// <summary>
        /// Whether a newer header than this one continued the log: a checkpoint beside a reader wrote a record of
        /// slots, and they were cleared or used again. That happens only after the header that names the record was synced,
        /// so this data file is an older copy. Its chain ends at the first of those slots, and recovery would cut
        /// every commit after it. A record that was never published leaves its slots as they were.
        /// This reads every trailer, so only an open that is about to cut or refuse the log asks: a chain that verifies
        /// to the end of the log has lost no commit to a cleared slot.
        /// </summary>
        /// <param name="accepted">The <see cref="AcceptedSalts"/> of the header that was opened.</param>
        /// <param name="root">Its <see cref="RetirementRoot"/>.</param>
        internal static bool IsContinued(Stream log, List<byte[]> accepted, long root)
        {
            // Records are only appended, and the header names the last one.
            var known = root / PAGE_SIZE;
            var trailer = new byte[WalChecksum.MetadataSize];
            var frame = new byte[WalChecksum.FrameSize];
            var slot = new byte[WalChecksum.FrameSize];
            for (var i = known; i < log.Length / WalChecksum.FrameSize; i++)
            {
                log.Position = i * WalChecksum.FrameSize + PAGE_SIZE;
                log.ReadRequired(trailer, 0, trailer.Length);
                if (new BufferSlice(trailer, 0, trailer.Length).ReadUInt32(WalRetirement.RecordMarkerPosition) != WalRetirement.Magic ||
                    !ReadFrame(log, i, frame) || !accepted.Exists(x => WalGeneration.Equal(x, Salt(frame)))) continue;
                var page = new BufferSlice(frame, 0, PAGE_SIZE);
                var count = page.ReadInt32(48);
                for (var entry = 0; entry < count && entry < WalRetirement.Capacity; entry++)
                {
                    var witness = WalRetirement.Decode(page, WalRetirement.EntriesPosition + entry * WalRetirement.EntrySize);
                    if (witness.Position < 0 || witness.Position >= i * PAGE_SIZE) continue;
                    if (!ReadFrame(log, witness.Position / PAGE_SIZE, slot) ||
                        ReadSlot(slot, witness.Position).TransactionID != witness.TransactionID) return true;
                }
            }
            return false;
        }

        /// <summary>The end of the last record of reclaimed slots that the header names, or 0.</summary>
        internal static long RetirementRoot(BufferSlice header) =>
            header[HeaderPage.P_FILE_VERSION] < HeaderPage.MVCC_FILE_VERSION ? 0 : header.ReadInt64(WalRetirement.RootPosition);
    }
}
