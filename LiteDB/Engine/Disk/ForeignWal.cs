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
    internal static partial class ForeignWal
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
            var buffer = new byte[PAGE_SIZE];
            var accepted = AcceptedSalts(header);
            // A 2-sync checkpoint copied the previous chain, which is replayed only while it is complete. Without that,
            // its frames are what later commits left of it, or the commits of another copy of this file.
            var previous = accepted.Count > 1 && RetirementRoot(header) == 0 && WalGeneration.Equal(accepted[0],
                WalGeneration.Select(header, log, (footer?.Position ?? log.Length) / WalChecksum.FrameSize * PAGE_SIZE)) ? accepted[1] : null;
            bool IsPrevious(byte[] salt) => previous != null && WalGeneration.Equal(previous, salt);
            bool IsOwn(byte[] salt) => !IsPrevious(salt) && accepted.Any(x => WalGeneration.Equal(x, salt));
            // The normal open: one frame tells.
            if ((footer?.Position ?? log.Length) >= WalChecksum.FrameSize && ReadFrame(log, 0, bytes) && IsOwn(Salt(bytes)))
                return Content.Ordinary;
            var end = footer?.Position ?? HeaderJournal.FindFooter(log);
            var frames = (end ?? log.Length) / WalChecksum.FrameSize;
            var generations = new List<Generation>();
            // The position of the last damaged or overwritten frame.
            var lastHit = -1L;
            var damagedFrames = 0L;
            var otherFrames = 0L;
            var blankFrames = 0L;
            var lastBlank = -1L;
            // A footer, or frames of the own generation: the log was obsolete when it was damaged.
            var tornCheckpoint = end != null;
            // Checkpoints beside a reader freed slots, which later transactions used again. The header names the
            // record of it, and the record itself can be damaged.
            var reclaimed = end != null && HoldsRetirementRoot(log, end.Value);
            var damagedRecord = false;
            var firstIntact = false;
            for (var i = 0L; i < frames; i++)
            {
                Generation current = null;
                var intact = ReadFrame(log, i, bytes);
                if (i == 0) firstIntact = intact;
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
                    if (!intact && bytes.All(x => x == 0))
                    {
                        blankFrames++;
                        lastBlank = i * PAGE_SIZE;
                        continue;
                    }
                    if (intact) otherFrames++;
                    else
                    {
                        damagedFrames++;
                        // A record has its mark in the trailer and in the page: one can survive.
                        damagedRecord |= IsRetirementRecord(bytes) || IsRetirementPage(bytes);
                    }
                    lastHit = i * PAGE_SIZE;
                    continue;
                }
                if (IsRetirementRecord(bytes)) reclaimed = true;
                else current.Slots.Add(ReadSlot(bytes, i * PAGE_SIZE));
            }
            damagedRecord |= EndsInRetirementRecord(log, frames * WalChecksum.FrameSize, end ?? log.Length);
            if (generations.Count == 0)
                return footer == null && HoldsUnreadableCommits(log, header) ? Content.UnreadableCommits : Content.Ordinary;
            // Nothing in a page of 5.x or in a database is random, so a document there can hold a whole frame. The content
            // of a frame can also look like a page of 5.x: without such commits, the frames are compared.
            if (footer == null && !firstIntact && HoldsUnreadableCommits(log, header))
                return Content.UnreadableCommits;

            // A slot that was reclaimed and not used again is blank: it held no newest version. In a chain that ends before
            // the sequence which the header copied, and without such slots, a blank frame is a write that a failed sync
            // lost: the checkpoint of a later open copied the frame from what was still cached.
            if (footer == null && !reclaimed && !damagedRecord && generations.Any(x => IsPrevious(x.Salt)))
            {
                damagedFrames += blankFrames;
                lastHit = Math.Max(lastHit, lastBlank);
            }

            // Damaged by the first, never acknowledged writes of the next generation, which a power loss tore
            // while the truncation before them was lost. Each frame that they hit can have held the newest
            // version of one page, so that many pages can differ although all commits were copied.
            var hidden = damagedFrames + otherFrames;
            var footerSalts = footer == null ? new List<byte[]>() : AcceptedSalts(new BufferSlice(footer.Header, 0, PAGE_SIZE));
            // The one sync of a 2-sync checkpoint was lost: its footer arrived, and parts of the log before it did not.
            if (footer != null) tornCheckpoint = footerSalts.Any(x => IsOwn(x) || IsPrevious(x));
            foreach (var generation in generations)
            {
                // The checkpoint of this generation began, so the data file can have moved on from it.
                var checkpointed = IsPrevious(generation.Salt) || footerSalts.Any(x => WalGeneration.Equal(x, generation.Salt));
                var committed = generations.Count == 1 && otherFrames == 0 ? ReadCommitted(log, generation.Salt, checkpointed ? footer : null, frames * PAGE_SIZE) : null;
                var damaged = committed == null && hidden > 0 && (checkpointed || tornCheckpoint);
                var unconfirmed = damaged ? ReadUnconfirmed(generation) : null;
                var confirmations = new Dictionary<uint, Slot>();
                // Commits that went on in the previous chain after the header copied it are in no checkpoint.
                var copied = IsPrevious(generation.Salt) ? WalGeneration.RedoSequence(header) : long.MaxValue;
                foreach (var page in committed ?? ReadDamaged(generation, confirmations))
                {
                    if (IsCopied(log, page.Value, data, page.Key, header, bytes, buffer)) continue;
                    // A newer version is intact, but the confirmation of its transaction was hit. Confirmations are
                    // always appended, other frames can be in reclaimed slots.
                    if (damaged && unconfirmed[page.Key].Any(x => (reclaimed || x.Position > page.Value) &&
                        lastHit > x.Position && lastHit > confirmations[page.Key].Position &&
                        IsCopied(log, x.Position, data, page.Key, header, bytes, buffer))) continue;
                    if (damaged && confirmations[page.Key].Sequence <= copied && --hidden >= 0) continue;
                    missing = page.Key;
                    return Content.MissingCommits;
                }
            }
            return Content.Obsolete;
        }

        /// <summary>
        /// The newest version of every page that a transaction with an intact confirmation left, and that
        /// confirmation.
        /// </summary>
        private static Dictionary<uint, long> ReadDamaged(Generation generation, Dictionary<uint, Slot> confirmations)
        {
            var transactions = generation.Slots.ToLookup(x => x.TransactionID);
            var visited = new HashSet<uint>();
            var pages = new Dictionary<uint, long>();
            foreach (var confirmation in generation.Slots.Where(x => x.Confirmed).OrderByDescending(x => x.Sequence))
            {
                if (!visited.Add(confirmation.TransactionID)) continue;
                foreach (var slot in transactions[confirmation.TransactionID].Reverse())
                {
                    if (pages.ContainsKey(slot.PageID)) continue;
                    pages.Add(slot.PageID, slot.Position);
                    confirmations.Add(slot.PageID, confirmation);
                }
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
        /// an encrypted log beside a data file that is opened without a password, or a database of its own.
        /// </summary>
        internal static bool HoldsUnreadableCommits(Stream log, BufferSlice own = null)
        {
            // A document in a database can hold the bytes of a trailer.
            if (IsEncrypted(log) || IsDatabase(log, own)) return true;
            var released = StartsWithReleasedPage(log);
            // Torn frames of this engine: read as 5.x pages, a trailer can pass for a commit.
            if (HoldsTrailer(log, released)) return false;
            // A 5.x log starts with a page of its own. If that one is damaged, the others have to prove more:
            // without any trailer, the content of a torn frame can pass for the header of a page.
            var bytes = new byte[PAGE_SIZE];
            for (var position = 0L; position + PAGE_SIZE <= log.Length; position += PAGE_SIZE)
            {
                log.Position = position;
                log.ReadRequired(bytes, 0, bytes.Length);
                var page = new BufferSlice(bytes, 0, PAGE_SIZE);
                // One damaged or blank page does not hide the commits after it.
                if (!IsReleasedPage(page)) continue;
                if (!released && page.ReadUInt16(BasePage.P_NEXT_FREE_POSITION) != PAGE_HEADER_SIZE +
                    page.ReadUInt16(BasePage.P_USED_BYTES) + page.ReadUInt16(BasePage.P_FRAGMENTED_BYTES)) continue;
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
            return HeaderJournal.HasEncryptedPreamble(bytes) || IsDamagedPreamble(bytes);
        }

        /// <summary>
        /// Nothing reads the unused part of an encryption preamble, so a log with damage there opens with its password.
        /// The salt and the password check are random, and a page of a plain log has no such bytes in their place.
        /// </summary>
        private static bool IsDamagedPreamble(byte[] page)
        {
            const int sector = 512;
            const int saltEnd = 1 + ENCRYPTION_SALT_SIZE;
            const int checkEnd = AesPreamble.CHECK_START + AesPreamble.CHECK_SIZE;
            if (page[0] != 1) return false;
            // A salt can look like the start of a page header, but what follows it is zero. A page has its free position there.
            var header = new BufferSlice(page, 0, PAGE_SIZE);
            if (DiskService.IsWalPagePrefix(header) && header.ReadUInt16(BasePage.P_NEXT_FREE_POSITION) >= PAGE_HEADER_SIZE) return false;
            int Zeros(int from, int to) => page.Skip(from).Take(to - from).Count(x => x == 0);
            var unused = sector - saltEnd - AesPreamble.CHECK_SIZE;
            return Zeros(1, saltEnd) <= 3 && Zeros(AesPreamble.CHECK_START, checkEnd) <= 4 &&
                Zeros(saltEnd, AesPreamble.CHECK_START) + Zeros(checkEnd, sector) >= unused - 16;
        }

        /// <summary>
        /// Whether a database has the name of this log, as "app-log.db" beside "app.db". A header in a log has the ID of
        /// its transaction where that of a data file has a checksum or, from 5.x, no transaction. It also comes last in a
        /// transaction and confirms it, so no page 1 follows an unconfirmed one.
        /// The footer of a checkpoint with an empty log is the exception: it starts with the header of the data file, which
        /// is <paramref name="own"/> if that is known. What follows in the footer can be torn.
        /// </summary>
        internal static bool IsDatabase(Stream log, BufferSlice own = null)
        {
            if (log.Length < PAGE_SIZE) return false;
            var bytes = new byte[2 * PAGE_SIZE];
            log.Position = 0;
            // An encrypted log is read in blocks, and its end can be torn.
            log.ReadRequired(bytes, 0, (int)Math.Min(log.Length / 16 * 16, bytes.Length));
            if (FileReaderV7.IsVersion(bytes)) return true;
            var header = new BufferSlice(bytes, 0, PAGE_SIZE);
            if (header.ReadString(HeaderPage.P_HEADER_INFO, HeaderPage.HEADER_INFO.Length) != HeaderPage.HEADER_INFO ||
                header.ReadBool(BasePage.P_IS_CONFIRMED) || HeaderJournal.StartsWithFooter(log)) return false;
            var transaction = header.ReadUInt32(BasePage.P_TRANSACTION_ID);
            return transaction == uint.MaxValue || (transaction == PageChecksum.Compute(header) &&
                    header.ReadInt64(HeaderPage.P_CREATION_TIME) != own?.ReadInt64(HeaderPage.P_CREATION_TIME)) ||
                new BufferSlice(bytes, PAGE_SIZE, PAGE_SIZE).ReadUInt32(BasePage.P_PAGE_ID) == 1;
        }

        // In a log that starts with a page of 5.x, a trailer elsewhere than in the place of a page header is content, also
        // if the header of its page is damaged.
        private static bool HoldsTrailer(Stream log, bool released)
        {
            var bytes = new byte[WalChecksum.TrailerIdentityBytes];
            for (var i = 0L; i * WalChecksum.FrameSize + PAGE_SIZE + bytes.Length <= log.Length; i++)
            {
                log.Position = i * WalChecksum.FrameSize + PAGE_SIZE;
                log.ReadRequired(bytes, 0, bytes.Length);
                if (WalChecksum.IsTrailer(new BufferSlice(bytes, 0, bytes.Length), i * PAGE_SIZE) &&
                    (released ? (i * WalChecksum.FrameSize + PAGE_SIZE) % PAGE_SIZE == 0 : !IsInReleasedPage(log, i))) return true;
            }
            return false;
        }

        /// <summary>
        /// Whether the trailer of this frame is content of a 5.x page: a document can hold the same bytes.
        /// Only the first trailer (and each 128th) is where a 5.x page has its header, which no document controls.
        /// </summary>
        internal static bool IsInReleasedPage(Stream log, long frame)
        {
            var position = frame * WalChecksum.FrameSize + PAGE_SIZE;
            return position % PAGE_SIZE != 0 && IsReleasedPage(log, position / PAGE_SIZE * PAGE_SIZE);
        }

        /// <summary>Whether this starts like a log of 5.x. The first page in a frame has another format.</summary>
        internal static bool StartsWithReleasedPage(Stream log) => log.Length >= PAGE_SIZE && IsReleasedPage(log, 0);

        private static bool IsReleasedPage(Stream log, long position)
        {
            var bytes = new byte[BasePage.P_PAGE_FORMAT + 1];
            log.Position = position;
            log.ReadRequired(bytes, 0, bytes.Length);
            return IsReleasedPage(new BufferSlice(bytes, 0, bytes.Length));
        }

        /// <summary>Whether this is the start of a page that a transaction of 5.x wrote.</summary>
        private static bool IsReleasedPage(BufferSlice page) =>
            (page.ReadInt64(0) != 0 || page.ReadInt64(8) != 0) && page[BasePage.P_PAGE_FORMAT] == PageChecksum.Legacy &&
            DiskService.IsWalPagePrefix(page) && page.ReadUInt32(BasePage.P_TRANSACTION_ID) != 0;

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

        internal static List<byte[]> AcceptedSalts(BufferSlice header)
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

        private static bool HoldsRetirementRoot(Stream log, long footer)
        {
            var header = new byte[PAGE_SIZE];
            log.Position = footer;
            log.ReadRequired(header, 0, header.Length);
            return new BufferSlice(header, 0, PAGE_SIZE).ReadInt64(WalRetirement.RootPosition) != 0;
        }

        private static bool IsRetirementRecord(byte[] frame) =>
            new BufferSlice(frame, PAGE_SIZE, WalChecksum.MetadataSize).ReadUInt32(WalRetirement.RecordMarkerPosition) == WalRetirement.Magic;

        private static bool IsRetirementPage(byte[] page) =>
            new BufferSlice(page, 0, page.Length).ReadUInt32(WalRetirement.PageMarkerPosition) == WalRetirement.Magic;

        /// <summary>Whether the log was cut off inside a record. An encrypted log is read in blocks of 16 bytes.</summary>
        private static bool EndsInRetirementRecord(Stream log, long position, long end)
        {
            var bytes = new byte[48];
            if (end - position < bytes.Length) return false;
            log.Position = position;
            log.ReadRequired(bytes, 0, bytes.Length);
            return IsRetirementPage(bytes);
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
                Sequence = metadata.ReadInt64(44)
            };
        }

        private static bool IsCopied(Stream log, long position, Stream data, uint pageID, BufferSlice header, byte[] bytes, byte[] page)
        {
            if (!ReadFrame(log, position / PAGE_SIZE, bytes)) return false;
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
