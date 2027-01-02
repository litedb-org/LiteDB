using System;
using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Temporary WAL footer, synced before overwriting data. Legacy conversion
    /// uses staged intent, redo, preparation, and confirmation records so torn
    /// encrypted metadata cannot masquerade as a committed transaction.
    /// </summary>
    internal sealed partial class HeaderJournal
    {
        internal const int Size = 2 * PAGE_SIZE;
        private const long Magic = 0x314C4E524A42444C; // LDBJRNL1
        private const long PreparedMagic = 0x315045525042444C; // LDBPREP1
        private const long HeaderIntentMagic = 0x324E49474542444C; // LDBEGIN2: header-only backup
        private const long IntentMagic = 0x314E49474542444C; // LDBEGIN1
        private const int P_MAGIC = 132;
        private const int P_POSITION = 140;
        private const int P_CRC = 148;
        private const int P_BODY_CRC = 152;
        internal byte[] Header { get; private set; }
        internal long Position { get; private set; }
        internal bool Legacy => Header[HeaderPage.P_FILE_VERSION] < HeaderPage.CHECKSUM_FILE_VERSION;
        internal bool ConfirmsLegacyBackup { get; private set; }
        internal long FooterBytes { get; private set; } = Size;
        internal bool IntentOnly { get; private set; }
        internal bool Prepared { get; private set; }
        /// <summary>Synced in one barrier with its WAL prefix (two- and one-sync checkpoints).</summary>
        internal bool SingleBarrier { get; private set; }
        private uint BodyChecksum { get; set; }

        internal void ValidateCheckpointWal(Stream stream, byte[] selectedHeader, bool primaryValid = false)
        {
            if (Legacy) return;
            // A new, validated salt proves data was synced before publication.
            // Otherwise this WAL can be needed to finish partial data overwrites;
            // discarding its damaged tail would certify a partial transaction.
            // A header of a two- or one-sync checkpoint still accepts the previous
            // chain's salt; with no redo sequence on either side this is salt equality.
            if (!WalGeneration.ShareGeneration(selectedHeader, Header)) return;
            // v13 may retain torn ciphertext in witnessed slots. Match the
            // verifier's frame-sized reads because AES blank-page normalization
            // otherwise makes the plaintext binding depend on chunk boundaries.
            var blockSize = Header[HeaderPage.P_FILE_VERSION] >= HeaderPage.MVCC_FILE_VERSION ? WalChecksum.FrameSize : PAGE_SIZE;
            if (BodyChecksum != ComputeBody(stream, Position, out _, blockSize))
            {
                // A single-barrier footer can be durable while its prefix is not: the barrier
                // never completed, so no data page changed. A later generation also overwrites
                // the prefix after the data sync. Either way a valid primary stays authoritative
                // and ordinary WAL recovery keeps the verified prefix (docs/checkpoint-modes.md).
                if (SingleBarrier && primaryValid && WalGeneration.BarrierMayBeIncomplete(selectedHeader, Header)) return;
                Reachability.Sometimes("refusal:checkpoint-redo-damaged");
                throw new PageChecksumException(FileOrigin.Log, 0);
            }
        }

        internal bool IsPublished(byte[] header)
        {
            var page = new BufferSlice(header, 0, PAGE_SIZE);
            var valid = page.ReadUInt32(BasePage.P_TRANSACTION_ID) == PageChecksum.Compute(page) &&
                page.ReadUInt32(BasePage.P_PAGE_ID) == 0;
            if (valid && header[HeaderPage.P_FILE_VERSION] > HeaderPage.CURRENT_FILE_VERSION)
                throw LiteException.UnsupportedFileVersion(header[HeaderPage.P_FILE_VERSION]);
            var published = valid && header[HeaderPage.P_FILE_VERSION] >= HeaderPage.CHECKSUM_FILE_VERSION;
            if (published)
            {
                PageChecksum.Validate(page, 0);
                new DataChecksumPolicy().Load(page);
                _ = new HeaderPage(new PageBuffer(header, 0, 0));
            }
            // Released engines cannot append after v10 publication.
            if (LegacyTail && published)
            {
                Reachability.Sometimes("refusal:legacy-tail-after-publication");
                throw new PageChecksumException(FileOrigin.Log, PAGE_SIZE);
            }
            if (IntentOnly && !published)
                for (var i = 0; i < PAGE_SIZE; i++)
                {
                    if ((i >= BasePage.P_TRANSACTION_ID && i <= BasePage.P_IS_CONFIRMED) || i == BasePage.P_PAGE_FORMAT || (i >= P_MAGIC && i < P_BODY_CRC + 4)) continue;
                    if (header[i] != Header[i]) throw new PageChecksumException(FileOrigin.Data, 0);
                }
            return published;
        }

        /// <summary>
        /// Whether these legacy records are what the conversion of <paramref name="header"/>'s own file
        /// leaves in the log: they carry its creation time and nothing else was appended. A footer that
        /// confirms no backup is from a checkpoint of a 5.x log and follows real commits.
        /// </summary>
        internal bool IsConversionOf(BufferSlice header, long length) =>
            (IntentOnly || (ConfirmsLegacyBackup && (Prepared || Position + Size == length))) &&
            new BufferSlice(Header, 0, PAGE_SIZE).ReadInt64(HeaderPage.P_CREATION_TIME) == header.ReadInt64(HeaderPage.P_CREATION_TIME);

        /// <summary>
        /// The header to write into the data file. The records number and mark their copy of a 5.x header. In the data file
        /// it is again one that no transaction wrote, which tells it from a damaged header (<see cref="LegacyPrimaryLayout"/>).
        /// </summary>
        internal byte[] RestorePrimary()
        {
            var bytes = (byte[])Header.Clone();
            if (!Legacy) return bytes;
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            page.Write(uint.MaxValue, BasePage.P_TRANSACTION_ID);
            page.Write(false, BasePage.P_IS_CONFIRMED);
            page.Clear(P_MAGIC, P_BODY_CRC + 4 - P_MAGIC);
            return bytes;
        }

        internal static HeaderJournal Read(Stream stream)
        {
            return ReadComplete(stream) ?? ReadPrepared(stream) ?? ReadIntent(stream);
        }

        private static HeaderJournal ReadIntent(Stream stream)
        {
            if (stream.Length < PAGE_SIZE) return null;
            var bytes = new byte[PAGE_SIZE];
            stream.Position = 0;
            stream.ReadRequired(bytes, 0, bytes.Length);
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            var headerOnly = page.ReadInt64(P_MAGIC) == HeaderIntentMagic;
            if ((!headerOnly && page.ReadInt64(P_MAGIC) != IntentMagic) || (bytes[HeaderPage.P_FILE_VERSION] != 8 && bytes[HeaderPage.P_FILE_VERSION] != 9)) return null;
            var expected = page.ReadUInt32(P_CRC);
            page.Write(0u, P_CRC);
            var actual = ~Crc32C.Update(uint.MaxValue, bytes, 0, bytes.Length);
            page.Write(expected, P_CRC);
            if (expected != actual) return null;
            _ = new HeaderPage(new PageBuffer(bytes, 0, 0));
            // An older engine may append commits after a completed conversion
            // backup. Find its footer at the position derived from the intent;
            // those later legacy transactions must not be discarded with it.
            var footer = headerOnly ? 2L * PAGE_SIZE : ((long)page.ReadUInt32(HeaderPage.P_LAST_PAGE_ID) + 2) * PAGE_SIZE;
            if (stream.Length >= footer + Size)
            {
                var complete = ReadComplete(stream, footer);
                if (complete?.ConfirmsLegacyBackup == true) return complete;
            }
            // An older engine may also append commits after unsealed records.
            var tail = headerOnly ? ReadLegacyTail(stream, bytes) : null;
            if (tail != null) return tail;
            if (stream.Length > footer + Size)
            {
                Reachability.Sometimes("refusal:legacy-tail-unrecognized");
                throw new PageChecksumException(FileOrigin.Log, footer);
            }
            // Redo has not been sealed. Ignore all of it, including torn AES
            // blocks whose random plaintext could otherwise look confirmed.
            return new HeaderJournal { Header = bytes, IntentOnly = true, FooterBytes = stream.Length };
        }

        private static HeaderJournal ReadComplete(Stream stream, long? recordPosition = null)
        {
            var position = recordPosition ?? stream.Length - Size;
            if (position < 0 || position % 16 != 0 || position > stream.Length - Size) return null;
            var bytes = new byte[Size];
            stream.Position = position;
            stream.ReadRequired(bytes, 0, bytes.Length);
            var descriptor = new BufferSlice(bytes, PAGE_SIZE, PAGE_SIZE);
            if (descriptor.ReadInt64(P_MAGIC) != Magic || descriptor.ReadInt64(P_POSITION) != position) return null;
            var expected = descriptor.ReadUInt32(P_CRC);
            descriptor.Write(0u, P_CRC);
            if (expected != ~Crc32C.Update(uint.MaxValue, bytes, 0, bytes.Length)) return null;
            var header = new byte[PAGE_SIZE];
            Buffer.BlockCopy(bytes, 0, header, 0, header.Length);
            var journal = new HeaderJournal
            {
                Header = header, Position = position, ConfirmsLegacyBackup = descriptor.ReadBool(BasePage.P_IS_CONFIRMED),
                BodyChecksum = descriptor.ReadUInt32(P_BODY_CRC),
                SingleBarrier = descriptor.ReadUInt32(WalGeneration.SingleBarrierPosition) == WalGeneration.SingleBarrierFlag,
                FooterBytes = position + Size == stream.Length ? Size : 0
            };
            var version = header[HeaderPage.P_FILE_VERSION];
            if (version != 8 && version != 9 && version != HeaderPage.CHECKSUM_FILE_VERSION && version != HeaderPage.INDEX_FILE_VERSION && version != HeaderPage.COMPACT_FILE_VERSION && version != HeaderPage.MVCC_FILE_VERSION) return null;
            if (journal.Legacy ? position % PAGE_SIZE != 0 : WalPadding.TrailingBytes(position) != 0) return null;
            if (!journal.Legacy)
            {
                var page = new BufferSlice(header, 0, PAGE_SIZE);
                PageChecksum.Validate(page, 0);
                new DataChecksumPolicy().Load(page);
            }
            else if (descriptor.ReadUInt32(P_BODY_CRC) != ComputeBody(stream, position, out _))
                throw new PageChecksumException(FileOrigin.Log, 0);
            if (journal.ConfirmsLegacyBackup && (!journal.Legacy || position < PAGE_SIZE)) return null;
            _ = new HeaderPage(new PageBuffer(header, 0, 0));
            return journal;
        }

        /// <summary>
        /// The position of a checkpoint's footer, also of one that is half damaged or that a longer log of the next
        /// generation left in the middle, or null. The descriptor or the copy of the header identifies it.
        /// </summary>
        internal static long? FindFooter(Stream stream)
        {
            var bytes = new byte[Size];
            for (var position = stream.Length / PAGE_SIZE * PAGE_SIZE - Size; position >= 0; position -= PAGE_SIZE)
                if (IsFooter(stream, position, bytes) && !HoldsFrame(stream, position)) return position;
            return null;
        }

        /// <summary>
        /// Whether this is the log of a checkpoint that had no frames to keep. The header copy alone does not tell, and a
        /// document can put the magic into page 1 of a database, which has that ID. A descriptor has none.
        /// </summary>
        internal static bool StartsWithFooter(Stream stream)
        {
            if (stream.Length < Size) return false;
            var bytes = new byte[PAGE_SIZE];
            stream.Position = PAGE_SIZE;
            stream.ReadRequired(bytes, 0, bytes.Length);
            var descriptor = new BufferSlice(bytes, 0, PAGE_SIZE);
            return descriptor.ReadInt64(P_MAGIC) == Magic && descriptor.ReadInt64(P_POSITION) == 0 &&
                descriptor.ReadUInt32(BasePage.P_PAGE_ID) == 0 && descriptor.ReadByte(BasePage.P_PAGE_TYPE) == 0;
        }

        // The content of a page can look like a footer. A real one is behind the frames of its generation.
        private static bool HoldsFrame(Stream stream, long position)
        {
            var bytes = new byte[WalChecksum.FrameSize];
            for (var i = position / WalChecksum.FrameSize; i * WalChecksum.FrameSize < position + Size && (i + 1) * WalChecksum.FrameSize <= stream.Length; i++)
            {
                stream.Position = i * WalChecksum.FrameSize;
                stream.ReadRequired(bytes, 0, bytes.Length);
                if (WalChecksum.IsFrame(bytes, i * PAGE_SIZE)) return true;
            }
            return false;
        }

        private static bool IsFooter(Stream stream, long position, byte[] bytes)
        {
            stream.Position = position;
            stream.ReadRequired(bytes, 0, bytes.Length);
            var descriptor = new BufferSlice(bytes, PAGE_SIZE, PAGE_SIZE);
            if (descriptor.ReadInt64(P_MAGIC) == Magic && descriptor.ReadInt64(P_POSITION) == position) return true;
            var header = new BufferSlice(bytes, 0, PAGE_SIZE);
            return header.ReadString(HeaderPage.P_HEADER_INFO, HeaderPage.HEADER_INFO.Length) == HeaderPage.HEADER_INFO &&
                header.ReadUInt32(BasePage.P_TRANSACTION_ID) == PageChecksum.Compute(header);
        }

        /// <summary>
        /// The second page of the journal a drain appended to the legacy log at <paramref name="position"/>.
        /// 5.x never writes page 0 with type 0, and an unconfirmed page is not redo, so its magic and
        /// position identify it even when the write of the journal was torn. The first page is an
        /// unconfirmed copy of the header, an ordinary page to legacy recovery.
        /// </summary>
        internal static bool IsDrainDescriptor(BufferSlice page, long position) =>
            page.ReadInt64(P_MAGIC) == Magic && page.ReadInt64(P_POSITION) == position - PAGE_SIZE &&
            page.ReadUInt32(BasePage.P_PAGE_ID) == 0 && page.ReadByte(BasePage.P_PAGE_TYPE) == 0 &&
            !page.ReadBool(BasePage.P_IS_CONFIRMED);

        private static HeaderJournal ReadPrepared(Stream stream)
        {
            // The conversion's final legacy confirmation can itself tear. The
            // preceding prepared page and redo were synced first and carry an
            // independent CRC, so current readers never trust that torn commit.
            var last = stream.Length / PAGE_SIZE * PAGE_SIZE - PAGE_SIZE;
            for (var position = last; position >= 0 && position >= last - PAGE_SIZE; position -= PAGE_SIZE)
            {
                var journal = ReadPrepared(stream, position);
                if (journal == null) continue;
                // A partial append can leave the sealed footer within this search
                // window. Prefer it so bytes after its descriptor remain WAL input,
                // rather than treating that tail as a torn conversion confirmation.
                var complete = ReadComplete(stream, position);
                if (complete != null) return complete;
                // A released engine's commit in the confirmation slot is legacy redo, not a tear.
                return IsLegacyAppend(stream, position + PAGE_SIZE, journal.Header, true) ? null : journal;
            }
            return null;
        }

        private static HeaderJournal ReadPrepared(Stream stream, long position)
        {
            if (position < PAGE_SIZE || stream.Length < position + PAGE_SIZE) return null;
            var bytes = new byte[PAGE_SIZE];
            stream.Position = position;
            stream.ReadRequired(bytes, 0, bytes.Length);
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            if (page.ReadInt64(P_MAGIC) != PreparedMagic || page.ReadInt64(P_POSITION) != position) return null;
            var expected = page.ReadUInt32(P_CRC);
            page.Write(0u, P_CRC);
            var actual = ~Crc32C.Update(uint.MaxValue, bytes, 0, bytes.Length);
            page.Write(expected, P_CRC);
            if (expected != actual || (bytes[HeaderPage.P_FILE_VERSION] != 8 && bytes[HeaderPage.P_FILE_VERSION] != 9)) return null;
            if (page.ReadUInt32(P_BODY_CRC) != ComputeBody(stream, position, out _))
                throw new PageChecksumException(FileOrigin.Log, 0);
            _ = new HeaderPage(new PageBuffer(bytes, 0, 0));
            return new HeaderJournal
            {
                Header = bytes, Position = position, ConfirmsLegacyBackup = true, Prepared = true,
                FooterBytes = stream.Length - position
            };
        }

        internal static void Write(Stream stream, byte[] header, bool conversion, WalChecksum checksums,
            bool promotion = false, Action<Stream> sync = null, uint? verifiedBody = null, bool singleBarrier = false)
        {
            var bytes = new byte[Size];
            Buffer.BlockCopy(header, 0, bytes, 0, PAGE_SIZE);
            if (conversion) Buffer.BlockCopy(header, 0, bytes, PAGE_SIZE, PAGE_SIZE);
            var descriptor = new BufferSlice(bytes, PAGE_SIZE, PAGE_SIZE);
            descriptor.Write(Magic, P_MAGIC);
            var length = stream.Length;
            descriptor.Write(length, P_POSITION);
            var transactionID = 0u;
            descriptor.Write(checksums.Enabled
                ? verifiedBody ?? ComputeVerifiedBody(stream, length, header, checksums)
                : ComputeBody(stream, length, out transactionID), P_BODY_CRC);
            if (header[HeaderPage.P_FILE_VERSION] < HeaderPage.CHECKSUM_FILE_VERSION)
            {
                // Use a fresh, unconfirmed ID: legacy checkpoint must never copy
                // the footer, nor may a future transaction accidentally commit it.
                transactionID = conversion ? 1 : checked(transactionID + 1);
                var copy = new BufferSlice(bytes, 0, PAGE_SIZE);
                copy.Write(transactionID, BasePage.P_TRANSACTION_ID);
                // The header of a rebuild by 5.0.9 to 5.0.17 is confirmed. Its copy, also a torn one, is no commit.
                copy.Write(false, BasePage.P_IS_CONFIRMED);
                descriptor.Write(transactionID, BasePage.P_TRANSACTION_ID);
            }
            descriptor.Write(conversion, BasePage.P_IS_CONFIRMED);
            if (singleBarrier) descriptor.Write(WalGeneration.SingleBarrierFlag, WalGeneration.SingleBarrierPosition);
            if (conversion)
            {
                var prepared = new BufferSlice(bytes, 0, PAGE_SIZE);
                prepared.Write(PreparedMagic, P_MAGIC);
                prepared.Write(length, P_POSITION);
                prepared.Write(descriptor.ReadUInt32(P_BODY_CRC), P_BODY_CRC);
                prepared.Write(0u, P_CRC);
                prepared.Write(~Crc32C.Update(uint.MaxValue, bytes, 0, PAGE_SIZE), P_CRC);
            }
            descriptor.Write(0u, P_CRC);
            descriptor.Write(~Crc32C.Update(uint.MaxValue, bytes, 0, bytes.Length), P_CRC);
            stream.Position = length;
            if (conversion)
            {
                // A legacy reader trusts confirmation bits. All redo and the
                // first footer page must reach storage BEFORE publishing one.
                stream.Write(bytes, 0, PAGE_SIZE);
                Sync(stream, sync);
                stream.Write(bytes, PAGE_SIZE, PAGE_SIZE);
            }
            else if (promotion)
            {
                for (var part = 0; part < 2; part++)
                {
                    stream.Write(bytes, part * PAGE_SIZE, PAGE_SIZE);
#if DEBUG || TESTING
                    Reachability.FaultPoint("promotion-after-journal-page-write");
                    EngineState.SimulateProcessCrash?.Invoke("promotion-after-journal-page-write");
#endif
                }
            }
            else stream.Write(bytes, 0, bytes.Length);
        }

        private static uint ComputeBody(Stream stream, long length, out uint transactionID, int blockSize = PAGE_SIZE)
        {
            var bytes = new byte[blockSize];
            var crc = uint.MaxValue;
            transactionID = 0;
            stream.Position = 0;
            for (long position = 0; position < length; position += blockSize)
            {
                var count = (int)Math.Min(bytes.Length, length - position);
                stream.ReadRequired(bytes, 0, count);
                if (count >= BasePage.P_TRANSACTION_ID + 4)
                    transactionID = Math.Max(transactionID, new BufferSlice(bytes, 0, PAGE_SIZE).ReadUInt32(BasePage.P_TRANSACTION_ID));
                crc = Crc32C.Update(crc, bytes, 0, count);
            }
            return ~crc;
        }

        /// <summary>Keep bounded legacy header redo while publishing mixed v10 coverage.</summary>
        internal static void BackupLegacyHeader(Stream log, byte[] header, Action<Stream> sync = null)
        {
            if (log.Length != 0) throw new IOException("Conversion requires a checkpointed WAL.");
            log.Position = 0;
            var page = new BufferSlice(new byte[PAGE_SIZE], 0, PAGE_SIZE);
            Buffer.BlockCopy(header, 0, page.Array, 0, PAGE_SIZE);
            page.Write(1u, BasePage.P_TRANSACTION_ID);
            page.Write(false, BasePage.P_IS_CONFIRMED);
            page.Write(HeaderIntentMagic, P_MAGIC);
            page.Write(0L, P_POSITION);
            page.Write(0u, P_BODY_CRC);
            page.Write(0u, P_CRC);
            page.Write(~Crc32C.Update(uint.MaxValue, page.Array, 0, PAGE_SIZE), P_CRC);
            // A torn first write must remain shorter than a legacy page. Once
            // its unconfirmed base header is durable, extending it cannot
            // accidentally publish a transaction, even with encrypted blocks.
            log.Write(page.Array, 0, 32);
            Sync(log, sync);
            log.Write(page.Array, 32, PAGE_SIZE - 32);
            Sync(log, sync);
            Buffer.BlockCopy(header, 0, page.Array, 0, PAGE_SIZE);
            page.Write(1u, BasePage.P_TRANSACTION_ID);
            page.Write(false, BasePage.P_IS_CONFIRMED);
            log.Write(page.Array, 0, PAGE_SIZE);
            // A surviving prepared record must imply that every redo page was
            // already durable, even if the subsequent preparation sync fails.
            Sync(log, sync);
        }

        // The engine passes its log barrier, which degrades on storage that cannot sync (#2242).
        private static void Sync(Stream stream, Action<Stream> sync)
        {
            if (sync != null) sync(stream);
            else stream.FlushToDisk();
        }
    }
}
