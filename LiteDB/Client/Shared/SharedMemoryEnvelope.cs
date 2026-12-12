using System;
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
        /// An envelope of this database written by a build with other coordination capabilities: the
        /// magic, ABI major, layout and namespace are this build's, only the capability word differs.
        /// A first opener (bootstrap held, exclusive DMS: no participant of any build is attached)
        /// resets such a map; any other opener refuses it (<see cref="Decode"/>). This relies on the
        /// bootstrap mutex name and the DMS byte staying the same across builds of ABI major 2.
        /// </summary>
        internal static bool IsOtherBuild(byte[] bytes, string path, SharedMutexNameStrategy strategy, out Guid authority)
        {
            authority = Guid.Empty;
            if (bytes.Length != SharedMemoryLayout.EnvelopeBytes || !Magic.SequenceEqual(bytes.Take(8)) ||
                BitConverter.ToInt64(bytes, 48) == SharedMemoryLayout.Capabilities) return false;
            var normalized = (byte[])bytes.Clone();
            Put(normalized, 48, SharedMemoryLayout.Capabilities);
            try { authority = Decode(normalized, path, identity: null, quiescent: true, strategy, allowIdentityMismatch: true).Authority; }
            catch (IOException) { return false; }
            return true;
        }

        /// <summary>
        /// Two envelope copies left by a publication killed inside one copy. Publication zeroes
        /// the map and writes A, then B, one after the other (bootstrap and rekey), so a cut leaves
        /// either a partial first copy beside a zero second one, or a complete, checksum-valid
        /// copy beside a partial copy of it. A partial copy is not zero, and each of its bytes is
        /// still zero or already equal to what that copy was being written with: the complete
        /// copy's byte, or, beside a zero copy, this build's fixed fields for this namespace.
        /// Only a first opener (bootstrap held, exclusive DMS) may reset it. Two different valid
        /// copies, or a byte this build would not have written, are no interrupted publication
        /// and still refuse. <paramref name="authority"/> is the complete copy's, if there is one.
        /// </summary>
        internal static bool IsInterruptedPublication(byte[] a, byte[] b, string path, SharedMutexNameStrategy strategy, out Guid authority)
        {
            authority = Guid.Empty;
            if (a.Length != SharedMemoryLayout.EnvelopeBytes || b.Length != a.Length || IsZero(a) && IsZero(b)) return false;
            if (IsZero(b)) return IsPartialOfThisBuild(a, path, strategy);
            if (IsZero(a)) return IsPartialOfThisBuild(b, path, strategy);
            return IsPartialCopyOf(a, b, path, strategy, out authority) || IsPartialCopyOf(b, a, path, strategy, out authority);
        }

        private static bool IsPartialCopyOf(byte[] complete, byte[] partial, string path, SharedMutexNameStrategy strategy, out Guid authority)
        {
            authority = Guid.Empty;
            if (complete.SequenceEqual(partial)) return false;
            for (var i = 0; i < partial.Length; i++)
                if (partial[i] != 0 && partial[i] != complete[i]) return false;
            try { authority = Decode(complete, path, identity: null, quiescent: false, strategy, allowIdentityMismatch: true).Authority; }
            catch (IOException) { return false; }
            return true;
        }

        // Fixed bytes this build writes for this namespace: magic, ABI, layout, capabilities, the
        // reserved zeros and the namespace hash. Sizes, capacities, authority, identity and the
        // checksum vary per publication, so any value there is consistent with a partial copy.
        private static bool IsPartialOfThisBuild(byte[] partial, string path, SharedMutexNameStrategy strategy)
        {
            var expected = new byte[SharedMemoryLayout.EnvelopeBytes];
            Buffer.BlockCopy(Magic, 0, expected, 0, Magic.Length);
            Put(expected, 8, SharedMemoryLayout.Major);
            Put(expected, 12, SharedMemoryLayout.EnvelopeBytes);
            Put(expected, 36, SharedMemoryLayout.Blocks);
            Put(expected, 40, SharedMemoryLayout.Control);
            Put(expected, 44, 8);
            Put(expected, 48, SharedMemoryLayout.Capabilities);
            Buffer.BlockCopy(NamespaceHash(path, strategy), 0, expected, 112, 32);
            for (var i = 0; i < HashOffset; i++)
            {
                if (i >= 16 && i < 36 || i >= 64 && i < 112) continue;
                if (partial[i] != 0 && partial[i] != expected[i]) return false;
            }
            return true;
        }

        internal static SharedMemoryEnvelope Decode(byte[] bytes, string path, string identity, bool quiescent = false, SharedMutexNameStrategy strategy = SharedMutexNameStrategy.Default)
            => Decode(bytes, path, identity, quiescent, strategy, allowIdentityMismatch: false);

        internal static SharedMemoryEnvelope DecodeForReuse(byte[] bytes, string path, bool quiescent = false, SharedMutexNameStrategy strategy = SharedMutexNameStrategy.Default)
            => Decode(bytes, path, identity: null, quiescent, strategy, allowIdentityMismatch: true);

        private static SharedMemoryEnvelope Decode(byte[] bytes, string path, string identity, bool quiescent,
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
                throw new IOException("Shared coordination database identity/namespace mismatch.");
            if (!NamespaceHash(path, strategy).SequenceEqual(bytes.Skip(112).Take(32)))
                throw new IOException("Shared coordination database identity/namespace mismatch.");
            var result = new SharedMemoryEnvelope(bytes);
            if (result.Processes < 1 || result.Processes > 65536 || result.Generations < 1 || result.Generations > 65536 ||
                result.Stride < SharedMemoryLayout.ReaderOffset + result.Generations * 8 || result.Stride % 4096 != 0 ||
                result.Size < SharedMemoryLayout.Blocks + (long)result.Processes * result.Stride ||
                result.Size > MaximumSize || result.Size % 4096 != 0 || result.Authority == Guid.Empty)
                throw new IOException("Invalid Shared coordination capacity/length.");
            if (!Hash(bytes.Take(HashOffset).ToArray()).SequenceEqual(bytes.Skip(HashOffset)) && !quiescent)
                throw new IOException("Damaged Shared coordination envelope checksum.");
            return result;
        }

        internal bool MatchesIdentity(string identity) => Hash(identity).SequenceEqual(Bytes.Skip(80).Take(32));

        internal bool MatchesNamespace(string path, SharedMutexNameStrategy strategy) =>
            NamespaceHash(path, strategy).SequenceEqual(Bytes.Skip(112).Take(32));

        internal bool HasValidChecksum() => Hash(Bytes.Take(HashOffset).ToArray()).SequenceEqual(Bytes.Skip(HashOffset));

        private static byte[] NamespaceHash(string path, SharedMutexNameStrategy strategy) =>
            Hash(path + "\0" + SharedMutexNameFactory.Create(path, strategy));
        internal static bool IsZero(byte[] bytes) => bytes.All(b => b == 0);
        internal static byte[] Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));
        internal static byte[] Hash(byte[] value) { using var sha = SHA256.Create(); return sha.ComputeHash(value); }
        private static void Put(byte[] b, int p, int value) => Buffer.BlockCopy(BitConverter.GetBytes(value), 0, b, p, 4);
        private static void Put(byte[] b, int p, long value) => Buffer.BlockCopy(BitConverter.GetBytes(value), 0, b, p, 8);
    }
}
