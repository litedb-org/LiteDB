using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    // Immutable little-endian ABI, independently hashed in both envelope pages.
    internal sealed class SharedMemoryEnvelope
    {
        internal readonly long Size;
        internal readonly int Processes, Generations, Stride;
        internal readonly Guid Authority;
        internal readonly byte[] Bytes;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("LDBSHM2\0");
        internal const int HashOffset = 224;
        internal const int MaximumSize = 512 * 1024 * 1024;

        private SharedMemoryEnvelope(byte[] bytes)
        {
            Bytes = bytes;
            Size = BitConverter.ToInt64(bytes, 16);
            Processes = BitConverter.ToInt32(bytes, 24);
            Generations = BitConverter.ToInt32(bytes, 28);
            Stride = BitConverter.ToInt32(bytes, 32);
            Authority = new Guid(bytes.Skip(64).Take(16).ToArray());
        }

        internal static SharedMemoryEnvelope Create(EngineSettings settings, string identity)
        {
            if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Shared ABI 2 requires little endian.");
            var processes = settings.SharedProcessCapacity;
            var generations = settings.SharedGenerationCapacity;
            if (processes < 1 || processes > 65536 || generations < 1 || generations > 65536)
                throw new ArgumentOutOfRangeException("Shared capacities must be between 1 and 65536.");
            var stride = checked((SharedMemoryLayout.ReaderOffset + generations * 8 + 4095) / 4096 * 4096);
            var minimum = checked(SharedMemoryLayout.Blocks + (long)stride * processes);
            var size = settings.SharedMemorySize == 0 ? minimum : settings.SharedMemorySize;
            if (size < minimum || size > MaximumSize || size % 4096 != 0)
                throw new ArgumentOutOfRangeException(nameof(settings.SharedMemorySize), "Shared map size must be page aligned, fit configured capacities and be at most 512 MiB.");
            var bytes = new byte[SharedMemoryLayout.EnvelopeBytes];
            Buffer.BlockCopy(Magic, 0, bytes, 0, Magic.Length);
            Put(bytes, 8, SharedMemoryLayout.Major);
            Put(bytes, 12, SharedMemoryLayout.EnvelopeBytes);
            Put(bytes, 16, size);
            Put(bytes, 24, processes);
            Put(bytes, 28, generations);
            Put(bytes, 32, stride);
            Put(bytes, 36, SharedMemoryLayout.Blocks);
            Put(bytes, 40, SharedMemoryLayout.Control);
            Put(bytes, 44, 8); // aligned atomic width
            Put(bytes, 48, SharedMemoryLayout.Capabilities); // required capability: native range liveness, own byte
            Buffer.BlockCopy(Guid.NewGuid().ToByteArray(), 0, bytes, 64, 16);
            Buffer.BlockCopy(Hash(identity), 0, bytes, 80, 32);
            Buffer.BlockCopy(NamespaceHash(settings.Filename, settings.SharedMutexNameStrategy), 0, bytes, 112, 32);
            Buffer.BlockCopy(Hash(bytes.Take(HashOffset).ToArray()), 0, bytes, HashOffset, 32);
            return new SharedMemoryEnvelope(bytes);
        }

        /// <summary>
        /// What a first opener finds: the envelope it can go on with, or null to reset the file.
        /// The first opener is provably alone (exclusive DMS, which every participant of ABI major 2
        /// shares on this file for its whole life, under any path), so the file is only leftover
        /// state. A move, a copy, another mount path or mutex name strategy, another build, a power
        /// loss and a process that ended at any store can leave any content of these two pages.
        /// Resetting it loses no committed data: every word of the map is about live processes or
        /// is computed from the data file and the log, and the caller validates and recovers those
        /// two after a reset as after a reuse. A missing coordination file means the same.
        /// Only a file that no LiteDB of this ABI major wrote is refused and kept.
        /// <paramref name="retired"/> gets the authorities whose wake name belongs to this path.
        /// </summary>
        /// <param name="head">The first two pages of the file, zero past its end.</param>
        internal static SharedMemoryEnvelope Leftover(byte[] head, long length, string path, string identity,
            SharedMutexNameStrategy strategy, string file, ICollection<Guid> retired)
        {
            RequireOwn(head, file);
            var a = Copy(head, 0);
            var b = Copy(head, SharedMemoryLayout.Page);
            foreach (var copy in new[] { a, b })
            {
                // Another namespace: the file was moved or copied here. A copy carries the authority
                // of its original, which can be in use, so its wake name is not ours to remove.
                if (!NamespaceHash(path, strategy).SequenceEqual(copy.Skip(112).Take(32))) continue;
                var authority = new Guid(copy.Skip(64).Take(16).ToArray());
                if (authority != Guid.Empty && !retired.Contains(authority)) retired.Add(authority);
            }
            if (!a.SequenceEqual(b)) return null;
            try
            {
                var envelope = Decode(a, path, identity, strategy);
                return envelope.Size == length ? envelope : null;
            }
            catch (IOException) { return null; }
        }

        internal static byte[] Copy(byte[] head, int offset) =>
            head.Skip(offset).Take(SharedMemoryLayout.EnvelopeBytes).ToArray();

        // Each page holds one copy: the magic, whole or partly written, and nothing past the envelope.
        // A newer ABI major may lock other bytes, so exclusive DMS says nothing about its processes.
        private static void RequireOwn(byte[] head, string file)
        {
            const string remedy = " LiteDB leaves the file as it is. If no process uses it, move or delete this one file and open " +
                "the database again. Never delete the '-log' file of the database: it can hold committed data.";
            foreach (var page in new[] { 0, SharedMemoryLayout.Page })
            {
                var magic = head.Skip(page).Take(Magic.Length).ToArray();
                if (magic.Where((value, i) => value != 0 && value != Magic[i]).Any() ||
                    head.Skip(page + SharedMemoryLayout.EnvelopeBytes).Take(SharedMemoryLayout.Page - SharedMemoryLayout.EnvelopeBytes).Any(value => value != 0))
                    throw new IOException("'" + file + "' is not a Shared coordination file of LiteDB, and Shared mode needs this name for its own." + remedy);
                var major = BitConverter.ToInt32(head, page + 8);
                if (magic.SequenceEqual(Magic) && major > SharedMemoryLayout.Major)
                    throw new IOException("'" + file + "' was written by a newer LiteDB version (Shared coordination ABI " + major +
                        "; this build uses " + SharedMemoryLayout.Major + ")." + remedy);
            }
        }

        internal static SharedMemoryEnvelope Decode(byte[] bytes, string path, string identity, SharedMutexNameStrategy strategy = SharedMutexNameStrategy.Default)
            => Decode(bytes, path, identity, strategy, allowIdentityMismatch: false);

        internal static SharedMemoryEnvelope DecodeForReuse(byte[] bytes, string path, SharedMutexNameStrategy strategy = SharedMutexNameStrategy.Default)
            => Decode(bytes, path, identity: null, strategy, allowIdentityMismatch: true);

        private static SharedMemoryEnvelope Decode(byte[] bytes, string path, string identity,
            SharedMutexNameStrategy strategy, bool allowIdentityMismatch)
        {
            if (bytes.Length != SharedMemoryLayout.EnvelopeBytes || !Magic.SequenceEqual(bytes.Take(8)))
                throw new IOException("Unknown Shared coordination magic.");
            if (BitConverter.ToInt32(bytes, 8) != SharedMemoryLayout.Major ||
                BitConverter.ToInt32(bytes, 12) != SharedMemoryLayout.EnvelopeBytes ||
                BitConverter.ToInt32(bytes, 36) != SharedMemoryLayout.Blocks ||
                BitConverter.ToInt32(bytes, 40) != SharedMemoryLayout.Control ||
                BitConverter.ToInt32(bytes, 44) != 8 ||
                BitConverter.ToInt64(bytes, 56) != 0 || bytes.Skip(144).Take(80).Any(b => b != 0))
                throw new IOException("Unsupported Shared coordination ABI/layout/capabilities.");
            var capabilities = BitConverter.ToInt64(bytes, 48);
            if (capabilities != SharedMemoryLayout.Capabilities)
                throw new IOException("Database " + path + " is in use in Shared mode by " +
                    (capabilities > SharedMemoryLayout.Capabilities ? "a newer" : "an older") + " LiteDB build (Shared coordination capabilities " +
                    capabilities + "; this build uses " + SharedMemoryLayout.Capabilities + "). Close that process, or run the same " +
                    "LiteDB version in every process that opens this database.");
            if (!allowIdentityMismatch && !Hash(identity).SequenceEqual(bytes.Skip(80).Take(32)))
                throw new IOException("Shared coordination database identity/namespace mismatch: the file at " + path + " is not the one that a process " +
                    "has open in Shared mode, or had until it was replaced. " + NativeAdmission.MovedFileHint);
            if (!NamespaceHash(path, strategy).SequenceEqual(bytes.Skip(112).Take(32)))
                throw new IOException("Shared coordination database identity/namespace mismatch: a process has database " + path +
                    " open in Shared mode under another path or with another mutex name strategy. Use the same path and the same " +
                    "strategy in every process, or close that process.");
            var result = new SharedMemoryEnvelope(bytes);
            if (result.Processes < 1 || result.Processes > 65536 || result.Generations < 1 || result.Generations > 65536 ||
                result.Stride < SharedMemoryLayout.ReaderOffset + result.Generations * 8 || result.Stride % 4096 != 0 ||
                result.Size < SharedMemoryLayout.Blocks + (long)result.Processes * result.Stride ||
                result.Size > MaximumSize || result.Size % 4096 != 0 || result.Authority == Guid.Empty)
                throw new IOException("Invalid Shared coordination capacity/length.");
            if (!Hash(bytes.Take(HashOffset).ToArray()).SequenceEqual(bytes.Skip(HashOffset)))
                throw new IOException("Damaged Shared coordination envelope checksum.");
            return result;
        }

        internal bool MatchesIdentity(string identity) => Hash(identity).SequenceEqual(Bytes.Skip(80).Take(32));

        private static byte[] NamespaceHash(string path, SharedMutexNameStrategy strategy) =>
            Hash(path + "\0" + SharedMutexNameFactory.Create(path, strategy));
        internal static bool IsZero(byte[] bytes) => bytes.All(b => b == 0);
        internal static byte[] Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));
        internal static byte[] Hash(byte[] value) { using var sha = SHA256.Create(); return sha.ComputeHash(value); }
        private static void Put(byte[] b, int p, int value) => Buffer.BlockCopy(BitConverter.GetBytes(value), 0, b, p, 4);
        private static void Put(byte[] b, int p, long value) => Buffer.BlockCopy(BitConverter.GetBytes(value), 0, b, p, 8);
    }
}
