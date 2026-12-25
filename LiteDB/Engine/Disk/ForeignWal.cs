using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Tells a log that recovery may cut from one that is the only copy of commits. A frame of another
    /// WAL generation is ordinary after a crash between the end of a checkpoint and the truncation of the
    /// log: the data file then holds every page the log committed. A log that was put beside another data
    /// file, or beside an older copy of its own, looks the same but its commits are nowhere else (#2785).
    /// Files carry no identity that separates the two, so the committed pages are compared with the data file.
    /// This only reads. All streams are plaintext.
    /// </summary>
    internal static class ForeignWal
    {
        private struct Slot
        {
            internal long Position;
            internal uint PageID, TransactionID, Count;
            internal bool Confirmed;
            internal long Sequence;
        }

        internal enum Content
        {
            /// <summary>Frames that this data file accepts, or nothing readable: ordinary recovery decides.</summary>
            Ordinary,
            /// <summary>Only another generation, and nothing in it is missing from the data file.</summary>
            Obsolete,
            /// <summary>Commits that the data file does not have.</summary>
            MissingCommits
        }

        /// <summary>
        /// What the log is to this data file.
        /// <paramref name="header"/> is the valid header in use and <paramref name="footer"/> the
        /// checkpoint's footer at the end of the log, if there is one.
        /// </summary>
        internal static Content Inspect(Stream log, Stream data, BufferSlice header, HeaderJournal footer)
        {
            var length = footer?.Position ?? log.Length;
            var frames = length / WalChecksum.FrameSize;
            var accepted = AcceptedSalts(header);
            var slots = new List<Slot>();
            byte[] salt = null;
            var foreign = false;
            var retired = false;
            var lastIntact = false;
            var bytes = new byte[WalChecksum.FrameSize];
            for (var i = 0L; i < frames; i++)
            {
                lastIntact = ReadFrame(log, i, bytes);
                if (!lastIntact) continue;
                var frameSalt = Salt(bytes);
                // A generation starts at the first frame, so a log this file wrote to since its last
                // checkpoint holds its frames first. What follows them was checkpointed before.
                if (accepted.Any(x => WalGeneration.Equal(x, frameSalt))) return Content.Ordinary;
                salt = salt ?? frameSalt;
                if (!WalGeneration.Equal(salt, frameSalt)) { lastIntact = false; continue; }
                foreign = true;
                var metadata = new BufferSlice(bytes, PAGE_SIZE, WalChecksum.MetadataSize);
                if (metadata.ReadUInt32(52) == WalRetirement.Magic) { retired = true; continue; }
                slots.Add(ReadSlot(bytes, i * PAGE_SIZE));
            }
            if (!foreign) return footer == null && HoldsUnreadableCommits(log) ? Content.MissingCommits : Content.Ordinary;
            if (!slots.Any(x => x.Confirmed)) return Content.Obsolete;

            var committed = ReadCommitted(log, salt, footer, frames * PAGE_SIZE);
            if (committed != null)
                return committed.Any(x => !IsCopied(log, x.Value, data, x.Key, header, bytes)) ? Content.MissingCommits : Content.Obsolete;

            // The chain is damaged. A footer proves that a checkpoint of this log began, so a gap can be
            // the first, never acknowledged frames of the next generation: only pages that no missing
            // transaction can have replaced say something. Without a footer keep whatever differs.
            if (footer != null && (retired || !lastIntact)) return Content.Obsolete;
            var pages = slots.ToLookup(x => x.TransactionID);
            var seen = new HashSet<uint>();
            var expected = long.MaxValue;
            foreach (var confirmation in slots.Where(x => x.Confirmed).OrderByDescending(x => x.Sequence))
            {
                var transaction = pages[confirmation.TransactionID].OrderByDescending(x => x.Position).ToArray();
                var complete = transaction.Length == confirmation.Count &&
                    (expected == long.MaxValue || confirmation.Sequence == expected);
                if (footer != null && !complete) return Content.Obsolete;
                expected = confirmation.Sequence - 1;
                foreach (var slot in transaction)
                    if (seen.Add(slot.PageID) && !IsCopied(log, slot.Position, data, slot.PageID, header, bytes)) return Content.MissingCommits;
            }
            return Content.Obsolete;
        }

        /// <summary>Whether a log without its data file holds anything committed.</summary>
        internal static bool HoldsCommits(Stream log)
        {
            var bytes = new byte[WalChecksum.FrameSize];
            for (var i = 0L; i < log.Length / WalChecksum.FrameSize; i++)
                if (ReadFrame(log, i, bytes) && ReadSlot(bytes, i * PAGE_SIZE).Confirmed) return true;
            return HoldsUnreadableCommits(log);
        }

        /// <summary>
        /// Commits that checksummed recovery cannot read: a 5.x log, which starts with a legacy page,
        /// or an encrypted log beside a data file that is opened without a password.
        /// </summary>
        internal static bool HoldsUnreadableCommits(Stream log)
        {
            var bytes = new byte[PAGE_SIZE];
            for (var position = 0L; position + PAGE_SIZE <= log.Length; position += PAGE_SIZE)
            {
                log.Position = position;
                log.ReadRequired(bytes, 0, bytes.Length);
                if (position == 0 && log.Length > PAGE_SIZE && HeaderJournal.HasEncryptedPreamble(bytes)) return true;
                var page = new BufferSlice(bytes, 0, PAGE_SIZE);
                if (page.ReadInt64(0) == 0 && page.ReadInt64(8) == 0) continue;
                if (page[BasePage.P_PAGE_FORMAT] != PageChecksum.Legacy || !DiskService.IsWalPagePrefix(page) ||
                    page.ReadUInt32(BasePage.P_TRANSACTION_ID) == 0) return false;
                if (page.ReadBool(BasePage.P_IS_CONFIRMED)) return true;
            }
            return false;
        }

        /// <summary>The last committed position of every page, or null when the chain does not verify to its end.</summary>
        private static Dictionary<uint, long> ReadCommitted(Stream log, byte[] salt, HeaderJournal footer, long length)
        {
            var checksums = new WalChecksum();
            checksums.Reset(salt);
            var recovery = new WalRecovery();
            var committed = new Dictionary<uint, long>();
            var open = new Dictionary<uint, List<KeyValuePair<uint, long>>>();
            try
            {
                if (footer != null)
                    checksums.Retirement = WalRetirement.Load(new BufferSlice(footer.Header, 0, PAGE_SIZE), log, checksums);
                foreach (var page in recovery.Read(WalRetirementReader.Read(log, checksums, length)))
                {
                    var id = page.ReadUInt32(BasePage.P_TRANSACTION_ID);
                    if (!open.TryGetValue(id, out var pages)) open[id] = pages = new List<KeyValuePair<uint, long>>();
                    pages.Add(new KeyValuePair<uint, long>(page.ReadUInt32(BasePage.P_PAGE_ID), page.WalFrame.Retired ? -1 : page.Position));
                    if (!page.ReadBool(BasePage.P_IS_CONFIRMED)) continue;
                    foreach (var entry in pages)
                        // The payload of a retired frame was copied before its slot was given away.
                        if (entry.Value < 0) committed.Remove(entry.Key);
                        else committed[entry.Key] = entry.Value;
                    open.Remove(id);
                }
                recovery.RequireRetirement(checksums.Retirement);
            }
            catch (PageChecksumException) { return null; }
            return recovery.InvalidTail ? null : committed;
        }

        private static List<byte[]> AcceptedSalts(BufferSlice header)
        {
            var salt = WalGeneration.HeaderSalt(header);
            var salts = new List<byte[]> { salt };
            if (WalGeneration.RedoSequence(header) != 0) salts.Add(WalGeneration.Predecessor(salt));
            return salts;
        }

        private static bool ReadFrame(Stream log, long index, byte[] bytes)
        {
            log.Position = index * WalChecksum.FrameSize;
            log.ReadRequired(bytes, 0, WalChecksum.FrameSize);
            return WalChecksum.IsFrame(bytes, index * PAGE_SIZE);
        }

        private static byte[] Salt(byte[] frame)
        {
            var salt = new byte[16];
            Buffer.BlockCopy(frame, PAGE_SIZE + 8, salt, 0, salt.Length);
            return salt;
        }

        private static Slot ReadSlot(byte[] frame, long position)
        {
            var page = new BufferSlice(frame, 0, PAGE_SIZE);
            var metadata = new BufferSlice(frame, PAGE_SIZE, WalChecksum.MetadataSize);
            return new Slot
            {
                Position = position,
                PageID = page.ReadUInt32(BasePage.P_PAGE_ID),
                TransactionID = page.ReadUInt32(BasePage.P_TRANSACTION_ID),
                Confirmed = page.ReadBool(BasePage.P_IS_CONFIRMED),
                Count = metadata.ReadUInt32(32),
                Sequence = metadata.ReadInt64(44)
            };
        }

        private static bool IsCopied(Stream log, long position, Stream data, uint pageID, BufferSlice header, byte[] bytes)
        {
            if (!ReadFrame(log, position / PAGE_SIZE, bytes)) return false;
            var page = new byte[PAGE_SIZE];
            if (pageID == 0) Buffer.BlockCopy(header.Array, header.Offset, page, 0, PAGE_SIZE);
            else
            {
                var start = BasePage.GetPagePosition(pageID);
                if (start + PAGE_SIZE > data.Length) return false;
                data.Position = start;
                data.ReadRequired(page, 0, PAGE_SIZE);
            }
            for (var i = 0; i < PAGE_SIZE; i++)
                if (page[i] != bytes[i] && !IsStamped(i, pageID == 0)) return false;
            return true;
        }

        /// <summary>Bytes that a checkpoint writes itself instead of copying them from the log.</summary>
        private static bool IsStamped(int index, bool header) =>
            (index >= BasePage.P_TRANSACTION_ID && index <= BasePage.P_IS_CONFIRMED) ||
            (header && (index == HeaderPage.P_FILE_VERSION || index == HeaderPage.P_INVALID_DATAFILE_STATE ||
                (index >= WalChecksum.SaltPosition && index <= WalGeneration.CopyFlagPosition) ||
                (index >= WalGeneration.RedoSequencePosition && index < EnginePragmas.P_INDEX_ORDER_VERSION) ||
                (index >= WalRetirement.RootPosition && index < WalRetirement.RootPosition + 20)));
    }
}
