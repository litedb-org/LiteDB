using System;
using System.Collections.Generic;
using System.IO;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal static class WalRetirementReader
    {
        /// <summary>
        /// Replay original witnesses at their original physical positions, followed
        /// by any new incarnation. A torn unconfirmed reuse cannot invalidate older
        /// acknowledged transactions; its later confirmation still needs a matching
        /// count and digest. Root records themselves are never reusable.
        /// </summary>
        /// <remarks>
        /// The bytes of a returned frame are only valid until the next one is read. With
        /// <paramref name="reusePage"/> the same holds for its position and metadata: for a caller that
        /// looks at each frame once, one page object then serves the whole WAL.
        /// </remarks>
        internal static IEnumerable<PageBuffer> Read(Stream raw, WalChecksum checksum, long length,
            Action<byte[]> observe = null, long from = 0, bool reusePage = false)
        {
            var bytes = new byte[WalChecksum.FrameSize];
            var metadata = new BufferSlice(bytes, PAGE_SIZE, WalChecksum.MetadataSize);
            PageBuffer page = null;
            for (long position = from; position < length; position += PAGE_SIZE)
            {
                checksum.Retirement.Slots.TryGetValue(position, out var witnesses);
                if (witnesses != null)
                    foreach (var witness in witnesses) yield return witness.Replay();
                raw.Position = position / PAGE_SIZE * WalChecksum.FrameSize;
                var count = raw.ReadFully(bytes, 0, bytes.Length);
                if (count != bytes.Length) throw new PageChecksumException(FileOrigin.Log, position);
                observe?.Invoke(bytes);
                if (page == null || !reusePage) page = new PageBuffer(bytes, 0, 0) { Origin = FileOrigin.Log };
                page.Position = position;
                var valid = true;
                try { page.WalFrame = checksum.Validate(page, metadata, position); }
                catch (PageChecksumException) when (witnesses != null) { valid = false; }
                if (!valid) continue;
                if (page.WalFrame.RetirementRecord) continue;
                var retired = false;
                if (witnesses != null)
                    foreach (var witness in witnesses) retired |= witness.Matches(page);
                if (!retired) yield return page;
            }
        }
    }
}
