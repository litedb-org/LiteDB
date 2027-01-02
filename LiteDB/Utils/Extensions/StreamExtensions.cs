using System;
using System.IO;
using LiteDB.Engine;
using static LiteDB.Constants;

namespace LiteDB
{
    internal static class StreamExtensions
    {
        /// <summary>
        /// A file as the engine opens it, without a wrapper and without a caller's overrides: what is written
        /// has left the process, and the handle stands for the file.
        /// </summary>
        internal static bool IsPlainFile(this Stream stream) => stream.GetType() == typeof(FileStream)
#if NET8_0_OR_GREATER
            || stream.GetType() == typeof(WalFileStream)
#endif
            ;

        /// <summary>
        /// Fill a buffer across short reads, stopping only at the requested count or EOF.
        /// </summary>
        public static int ReadFully(this Stream stream, byte[] buffer, int offset, int count)
        {
            var total = 0;
            while (total < count)
            {
                var read = stream.Read(buffer, offset + total, count - total);
                if (read == 0) break;
                total += read;
            }
            return total;
        }

        public static void ReadRequired(this Stream stream, byte[] buffer, int offset, int count)
        {
            if (stream.ReadFully(buffer, offset, count) != count)
            {
                throw new EndOfStreamException("The stream ended before the requested data was read.");
            }
        }

        /// <summary>
        /// Flush to disk through engine wrappers. At the file boundary, <see cref="NativeFileSync"/>
        /// syncs the descriptor so that Unix sync failures are reported (FileStream.Flush(true) loses them).
        /// A failed sync is marked (<see cref="WriteFailure.IsSync"/>): it is never only a refused write.
        /// </summary>
        public static void FlushToDisk(this Stream stream)
        {
            if (stream is AesStream encrypted)
            {
                encrypted.FlushToDisk();
            }
            else if (stream is ConcurrentStream concurrent)
            {
                concurrent.FlushToDisk();
            }
            else if (stream is ChecksummedWalStream wal)
            {
                wal.FlushToDisk();
            }
            else
            {
                try { SyncStorage(stream); }
                catch (Exception ex) when (NativeFileSync.MarkFailedSync(ex)) { throw; }
            }
        }

        private static void SyncStorage(Stream stream)
        {
            // Writes that the stream still buffers can be refused, by a full disk for example. A caller's
            // subclass may sync in any flush.
            if (stream.GetType() == typeof(FileStream) || SharedFileHandles.IsLease(stream)) stream.Flush();
            try
            {
                if (stream is FileStream file) NativeFileSync.FlushToDisk(file);
#if DEBUG || TESTING
                else if (stream is IDurableStream durable) durable.FlushToDisk();
#endif
                else stream.Flush();
            }
            catch (Exception ex) when (WriteFailure.MarkSync(ex)) { throw; }
        }
    }
}
