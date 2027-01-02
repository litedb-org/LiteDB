using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LiteDB.Tests.Internals
{
    /// <summary>
    /// A real file as Linux caches it: a write makes blocks dirty, a failed writeback makes them clean without storing
    /// them, and one sync reports it. Only writes that change bytes are seen here; <see cref="WrittenAgain"/> tells of
    /// the others.
    /// </summary>
    internal sealed class LinuxFileCache
    {
        private const int Block = 4096;
        private readonly string _path;
        private readonly HashSet<long> _dirty = new HashSet<long>();
        private byte[] _seen, _durable;
        private bool _error;

        internal LinuxFileCache(string path)
        {
            _path = path;
            _seen = Read(path);
            _durable = (byte[])_seen.Clone();
        }

        internal static byte[] Read(string path)
        {
            if (!File.Exists(path)) return Array.Empty<byte>();
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new MemoryStream();
            file.CopyTo(bytes);
            return bytes.ToArray();
        }

        internal void WrittenAgain(long start, int count)
        {
            lock (_dirty) for (var block = start / Block; block <= (start + count - 1) / Block; block++) _dirty.Add(block);
        }

        private static bool Same(byte[] a, byte[] b, int start, int count)
        {
            if (start + count > a.Length || start + count > b.Length) return false;
            for (var i = start; i < start + count; i++) if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>The system writes what is dirty, or loses it; then the next sync that asks gets the error.</summary>
        internal void Writeback(bool fail)
        {
            lock (_dirty)
            {
                var now = Read(_path);
                for (long block = 0; block * Block < now.Length; block++)
                    if (!Same(now, _seen, (int)(block * Block), (int)Math.Min(Block, now.Length - block * Block))) _dirty.Add(block);
                _seen = now;
                Array.Resize(ref _durable, now.Length);
                if (fail) _error |= _dirty.Count > 0;
                else foreach (var block in _dirty.Where(x => x * Block < now.Length))
                    Buffer.BlockCopy(now, (int)(block * Block), _durable, (int)(block * Block), (int)Math.Min(Block, now.Length - block * Block));
                _dirty.Clear();
            }
        }

        /// <summary>What a sync returns: EIO once after a failed writeback.</summary>
        internal int Report()
        {
            lock (_dirty)
            {
                var error = _error;
                _error = false;
                return error ? 5 : 0;
            }
        }

        internal int Sync()
        {
            this.Writeback(false);
            return this.Report();
        }

        internal byte[] AfterPowerLoss()
        {
            lock (_dirty) return (byte[])_durable.Clone();
        }
    }
}
