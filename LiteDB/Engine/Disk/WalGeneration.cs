using System;
using System.IO;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Header state written by a two- or one-sync checkpoint (docs/checkpoint-modes.md). Bytes 156..159
    /// hold the commit sequence Q of the WAL chain that the checkpoint copied. That chain carries salt
    /// <see cref="Predecessor"/>(header salt) and is replayed again only while it is complete through Q:
    /// a gap means a newer generation overwrote it after the data sync, and a partial old chain would
    /// roll pages back. Zero, as in every header of the four-sync protocol, means no previous chain.
    /// </summary>
    internal static class WalGeneration
    {
        internal const int RedoSequencePosition = 156;

        /// <summary>
        /// Header byte 129: page 0 written by a two- or one-sync copy before its final header. It tells a
        /// started copy from an incomplete barrier when the redo turns out damaged. Zero otherwise.
        /// </summary>
        internal const int CopyFlagPosition = 129;
        internal const byte CopyFlag = 0xC2;

        /// <summary>Descriptor flag of a footer synced in one barrier with its WAL prefix (CKS2).</summary>
        internal const uint SingleBarrierFlag = 0x32534B43;
        internal const int SingleBarrierPosition = 156;

        internal static uint RedoSequence(BufferSlice header) => header.ReadUInt32(RedoSequencePosition);

        internal static byte[] HeaderSalt(BufferSlice header)
        {
            var salt = new byte[16];
            Buffer.BlockCopy(header.Array, header.Offset + WalChecksum.SaltPosition, salt, 0, salt.Length);
            return salt;
        }

        /// <summary>The first eight bytes count as a little-endian integer; the rest stay random.</summary>
        internal static byte[] Successor(byte[] salt) => Step(salt, 1);

        internal static byte[] Predecessor(byte[] salt) => Step(salt, ulong.MaxValue);

        private static byte[] Step(byte[] salt, ulong delta)
        {
            var result = (byte[])salt.Clone();
            var value = BitConverter.ToUInt64(result, 0);
            if (!BitConverter.IsLittleEndian) value = Reverse(value);
            value = unchecked(value + delta);
            var bytes = BitConverter.GetBytes(BitConverter.IsLittleEndian ? value : Reverse(value));
            Buffer.BlockCopy(bytes, 0, result, 0, 8);
            return result;
        }

        private static ulong Reverse(ulong value)
        {
            var bytes = BitConverter.GetBytes(value);
            Array.Reverse(bytes);
            return BitConverter.ToUInt64(bytes, 0);
        }

        internal static bool Equal(byte[] a, byte[] b)
        {
            for (var i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>Whether the two headers accept a common WAL generation salt.</summary>
        internal static bool ShareGeneration(byte[] a, byte[] b)
        {
            var sa = HeaderSalt(new BufferSlice(a, 0, PAGE_SIZE));
            var sb = HeaderSalt(new BufferSlice(b, 0, PAGE_SIZE));
            if (Equal(sa, sb)) return true;
            var qa = RedoSequence(new BufferSlice(a, 0, PAGE_SIZE)) != 0;
            var qb = RedoSequence(new BufferSlice(b, 0, PAGE_SIZE)) != 0;
            var pa = qa ? Predecessor(sa) : null;
            var pb = qb ? Predecessor(sb) : null;
            return (qa && Equal(pa, sb)) || (qb && Equal(sa, pb)) || (qa && qb && Equal(pa, pb));
        }

        /// <summary>
        /// A single-barrier footer's prefix no longer matches and the primary is valid. Under modeled
        /// power loss that primary is either the footer's own header copy (the barrier did not complete,
        /// so no data page changed) or the copy's final header with salt succ(G) and a redo sequence (a
        /// later generation overwrote the prefix after the data sync). Any other primary was written
        /// during the copy: the redo is damaged and must not be discarded.
        /// </summary>
        internal static bool BarrierMayBeIncomplete(byte[] primary, byte[] journal)
        {
            var same = true;
            for (var i = 0; i < PAGE_SIZE && same; i++) same = primary[i] == journal[i];
            if (same) return true;
            var page = new BufferSlice(primary, 0, PAGE_SIZE);
            // Two- and one-sync checkpoints copy only a chain with the header's own salt (a replayed
            // previous chain is checkpointed with four syncs), so their final header has its successor.
            // Every earlier page 0 of the copy carries the copy flag.
            return primary[CopyFlagPosition] == 0 && RedoSequence(page) != 0 &&
                Equal(HeaderSalt(page), Successor(HeaderSalt(new BufferSlice(journal, 0, PAGE_SIZE))));
        }

        /// <summary>
        /// The salt of the frames in use: the header salt, or the previous chain's while that chain is
        /// complete through the recorded sequence. <paramref name="raw"/> reads plaintext frames;
        /// <paramref name="length"/> is the logical WAL length without any footer.
        /// </summary>
        internal static byte[] Select(BufferSlice header, Stream raw, long length)
        {
            var salt = HeaderSalt(header);
            var sequence = RedoSequence(header);
            if (sequence == 0) return salt;
            // Publishing a retirement root clears Q; a header with both was not written by this engine.
            if (header[HeaderPage.P_FILE_VERSION] >= HeaderPage.MVCC_FILE_VERSION && header.ReadInt64(WalRetirement.RootPosition) != 0)
                throw new PageChecksumException(FileOrigin.Data, 0);
            if (raw == null || length < PAGE_SIZE) return salt;
            var previous = Predecessor(salt);
            var probe = new WalChecksum();
            probe.Reset(previous);
            var recovery = new WalRecovery();
            foreach (var _ in recovery.Read(WalRetirementReader.Read(raw, probe, length / PAGE_SIZE * PAGE_SIZE)))
                if (recovery.Sequence >= sequence) return previous;
            return recovery.Sequence >= sequence ? previous : salt;
        }
    }
}
