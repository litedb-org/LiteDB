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
            internal uint PageID, TransactionID;
            internal bool Confirmed;
            internal long Sequence;
        }

        /// <summary>The intact frames of one generation, in the order of the log.</summary>
        private sealed class Generation
        {
            internal byte[] Salt;
            internal readonly List<Slot> Slots = new List<Slot>();
        }

        internal enum Content
        {
            /// <summary>The log starts with frames of this data file, or nothing in it is readable: ordinary recovery decides.</summary>
            Ordinary,
            /// <summary>Only other generations, and no commit that is known to be missing from the data file.</summary>
            Obsolete,
            /// <summary>Commits that the data file does not have.</summary>
            MissingCommits,
            /// <summary>Commits of a format or encryption that cannot be compared.</summary>
            UnreadableCommits
        }

        /// <summary>
        /// What the log is to this data file. <paramref name="header"/> is the valid header in use and
        /// <paramref name="footer"/> the checkpoint's footer at the end of the log, if there is one.
        /// <paramref name="missing"/> is the first page found that differs.
        /// </summary>
        internal static Content Inspect(Stream log, Stream data, BufferSlice header, HeaderJournal footer, out uint missing)
        {
            missing = 0;
            var bytes = new byte[WalChecksum.FrameSize];
            var accepted = AcceptedSalts(header);
            bool IsOwn(byte[] salt) => accepted.Any(x => WalGeneration.Equal(x, salt));
            // The normal open: one frame tells.
            if ((footer?.Position ?? log.Length) >= WalChecksum.FrameSize && ReadFrame(log, 0, bytes) && IsOwn(Salt(bytes)))
                return Content.Ordinary;
            var end = footer?.Position ?? HeaderJournal.FindFooter(log);
            var frames = (end ?? log.Length) / WalChecksum.FrameSize;
            var generations = new List<Generation>();
            var damagedFrames = 0L;
            var otherFrames = 0L;
            // A footer, or frames of the own generation: the log was obsolete when it was damaged.
            var tornCheckpoint = footer == null && end != null;
            for (var i = 0L; i < frames; i++)
            {
                Generation current = null;
                var intact = ReadFrame(log, i, bytes);
                var salt = Salt(bytes);
                var own = IsOwn(salt);
                if (intact && !own)
                {
                    current = generations.FirstOrDefault(x => WalGeneration.Equal(x.Salt, salt));
                    if (current == null) generations.Add(current = new Generation { Salt = salt });
                }
                // A generation starts at the first frame: what follows its frames was checkpointed before.
                else if (intact && generations.Count == 0) return Content.Ordinary;
                tornCheckpoint |= own;
                if (current == null)
                {
                    // A slot that was reclaimed and not used again is blank. It held no newest version.
                    if (intact) otherFrames++;
                    else if (bytes.Any(x => x != 0)) damagedFrames++;
                    continue;
                }
                if (!IsRetirementRecord(bytes)) current.Slots.Add(ReadSlot(bytes, i * PAGE_SIZE));
            }
            if (generations.Count == 0)
                return footer == null && HoldsUnreadableCommits(log) ? Content.UnreadableCommits : Content.Ordinary;

            // Damaged by the first, never acknowledged writes of the next generation, which a power loss tore
            // while the truncation before them was lost. Each frame that they hit can have held the newest
            // version of one page, so that many pages can differ although all commits were copied.
            var hidden = damagedFrames + otherFrames;
            foreach (var generation in generations)
            {
                // The checkpoint of this generation began, so the data file can have moved on from it.
                var checkpointed = footer != null && AcceptedSalts(new BufferSlice(footer.Header, 0, PAGE_SIZE))
                    .Any(x => WalGeneration.Equal(x, generation.Salt));
                var committed = generations.Count == 1 && otherFrames == 0 ? ReadCommitted(log, generation.Salt, checkpointed ? footer : null, frames * PAGE_SIZE) : null;
                var damaged = committed == null && hidden > 0 && (checkpointed || (footer == null && tornCheckpoint));
                var unconfirmed = damaged ? ReadUnconfirmed(generation) : null;
                foreach (var page in committed ?? ReadDamaged(generation))
                {
                    if (IsCopied(log, page.Value, data, page.Key, header, bytes)) continue;
                    // The newest version is intact, but the confirmation of its transaction was hit.
                    if (damaged && unconfirmed[page.Key].Any(x => IsCopied(log, x.Position, data, page.Key, header, bytes))) continue;
                    if (damaged && --hidden >= 0) continue;
                    missing = page.Key;
                    return Content.MissingCommits;
                }
            }
            return Content.Obsolete;
        }

        /// <summary>The newest version of every page that a transaction with an intact confirmation left.</summary>
        private static Dictionary<uint, long> ReadDamaged(Generation generation)
        {
            var transactions = generation.Slots.ToLookup(x => x.TransactionID);
            var visited = new HashSet<uint>();
            var pages = new Dictionary<uint, long>();
            foreach (var confirmation in generation.Slots.Where(x => x.Confirmed).OrderByDescending(x => x.Sequence))
            {
                if (!visited.Add(confirmation.TransactionID)) continue;
                foreach (var slot in transactions[confirmation.TransactionID].Reverse())
                    if (!pages.ContainsKey(slot.PageID)) pages.Add(slot.PageID, slot.Position);
            }
            return pages;
        }

        /// <summary>The intact slots, by page, of transactions without an intact confirmation.</summary>
        private static ILookup<uint, Slot> ReadUnconfirmed(Generation generation)
        {
            var confirmed = new HashSet<uint>(generation.Slots.Where(x => x.Confirmed).Select(x => x.TransactionID));
            return generation.Slots.Where(x => !confirmed.Contains(x.TransactionID)).ToLookup(x => x.PageID);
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
            if (IsEncrypted(log)) return true;
            // Torn frames of this engine: read as 5.x pages, a trailer can pass for a commit.
            if (HoldsTrailer(log)) return false;
            var bytes = new byte[PAGE_SIZE];
            for (var position = 0L; position + PAGE_SIZE <= log.Length; position += PAGE_SIZE)
            {
                log.Position = position;
                log.ReadRequired(bytes, 0, bytes.Length);
                var page = new BufferSlice(bytes, 0, PAGE_SIZE);
                if (page.ReadInt64(0) == 0 && page.ReadInt64(8) == 0) continue;
                // One damaged page does not hide the commits after it.
                if (page[BasePage.P_PAGE_FORMAT] != PageChecksum.Legacy || !DiskService.IsWalPagePrefix(page) ||
                    page.ReadUInt32(BasePage.P_TRANSACTION_ID) == 0) continue;
                if (page.ReadBool(BasePage.P_IS_CONFIRMED)) return true;
            }
            return false;
        }

        /// <summary>Whether the log, read without a password, starts with an encryption preamble and goes on.</summary>
        internal static bool IsEncrypted(Stream log)
        {
            if (log.Length <= PAGE_SIZE) return false;
            var bytes = new byte[PAGE_SIZE];
            log.Position = 0;
            log.ReadRequired(bytes, 0, bytes.Length);
            return HeaderJournal.HasEncryptedPreamble(bytes);
        }

        private static bool HoldsTrailer(Stream log)
        {
            var bytes = new byte[WalChecksum.TrailerIdentityBytes];
            for (var i = 0L; i * WalChecksum.FrameSize + PAGE_SIZE + bytes.Length <= log.Length; i++)
            {
                log.Position = i * WalChecksum.FrameSize + PAGE_SIZE;
                log.ReadRequired(bytes, 0, bytes.Length);
                if (WalChecksum.IsTrailer(new BufferSlice(bytes, 0, bytes.Length), i * PAGE_SIZE)) return true;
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
                    // A reclaimed slot held a version that is not the newest, or that was copied before.
                    if (!page.WalFrame.Retired)
                        pages.Add(new KeyValuePair<uint, long>(page.ReadUInt32(BasePage.P_PAGE_ID), page.Position));
                    if (!page.ReadBool(BasePage.P_IS_CONFIRMED)) continue;
                    foreach (var entry in pages) committed[entry.Key] = entry.Value;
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

        private static bool IsRetirementRecord(byte[] frame) =>
            new BufferSlice(frame, PAGE_SIZE, WalChecksum.MetadataSize).ReadUInt32(WalRetirement.RecordMarkerPosition) == WalRetirement.Magic;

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

        /// <summary>Whether a page of the data file is beyond its end, blank, or fails its own checksum, which a legacy page does not have.</summary>
        internal static bool IsDamaged(Stream data, uint pageID)
        {
            var position = BasePage.GetPagePosition(pageID);
            if (position + PAGE_SIZE > data.Length) return true;
            var bytes = new byte[PAGE_SIZE];
            data.Position = position;
            data.ReadRequired(bytes, 0, bytes.Length);
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            return page.All(0) || (page[BasePage.P_PAGE_FORMAT] == PageChecksum.Checksummed &&
                page.ReadUInt32(BasePage.P_TRANSACTION_ID) != PageChecksum.Compute(page));
        }

        /// <summary>Bytes that a checkpoint writes itself instead of copying them from the log.</summary>
        private static bool IsStamped(int index, bool header) =>
            (index >= BasePage.P_TRANSACTION_ID && index <= BasePage.P_IS_CONFIRMED) ||
            (header && (index == HeaderPage.P_FILE_VERSION || index == HeaderPage.P_INVALID_DATAFILE_STATE ||
                (index >= WalChecksum.SaltPosition && index <= WalGeneration.CopyFlagPosition) ||
                (index >= WalGeneration.RedoSequencePosition && index < EnginePragmas.P_INDEX_ORDER_VERSION) ||
                (index >= WalRetirement.RootPosition && index < WalRetirement.RootPosition + WalRetirement.RootSize)));
    }
}
