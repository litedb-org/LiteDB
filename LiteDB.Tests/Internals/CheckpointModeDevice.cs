using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB.Engine;

namespace LiteDB.Internals
{
    /// <summary>
    /// Modeled power loss for checkpoint modes: a caller stream that records every write, truncation
    /// and device sync in one order shared with the other file. Only synced bytes are durable; any
    /// subset of later writes may also reach the device, each possibly torn (docs/checkpoint-modes.md).
    /// </summary>
    internal sealed class CheckpointModeDevice : MemoryStream, IDurableStream
    {
        internal sealed class Event
        {
            internal CheckpointModeDevice Device;
            internal long Position;
            internal byte[] Bytes;      // a write
            internal long? Length;      // a truncation or extension
            internal byte[] Synced;     // a sync: the complete durable image afterwards
        }

        private readonly List<Event> _events;
        internal byte[] Durable = Array.Empty<byte>();
        internal int Syncs;
        internal bool Recording;

        internal CheckpointModeDevice(List<Event> events) { _events = events; }

        public void FlushToDisk()
        {
            Durable = ToArray();
            Syncs++;
            if (Recording) _events.Add(new Event { Device = this, Synced = Durable });
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Recording) _events.Add(new Event { Device = this, Position = Position, Bytes = buffer.Skip(offset).Take(count).ToArray() });
            base.Write(buffer, offset, count);
        }

#if NETCOREAPP
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Recording) _events.Add(new Event { Device = this, Position = Position, Bytes = buffer.ToArray() });
            base.Write(buffer);
        }
#endif

        public override void WriteByte(byte value) => this.Write(new[] { value }, 0, 1);

        public override void SetLength(long value)
        {
            if (Recording) _events.Add(new Event { Device = this, Length = value });
            base.SetLength(value);
        }

        public override void Flush() { }

        /// <summary>
        /// Durable image of <paramref name="device"/> when power fails after the first
        /// <paramref name="count"/> recorded events. Writes since its last sync persist as
        /// <paramref name="variant"/> chooses; truncations persist unless no pending write does.
        /// </summary>
        internal static byte[] Image(List<Event> events, int count, CheckpointModeDevice device, byte[] start, string variant)
        {
            var image = start;
            var pending = new List<Event>();
            foreach (var e in events.Take(count).Where(e => e.Device == device))
            {
                if (e.Synced != null) { image = e.Synced; pending.Clear(); }
                else pending.Add(e);
            }
            var writes = pending.Where(e => e.Bytes != null).ToList();
            // Callers may damage the image: never hand out the shared sync snapshot.
            if (variant == "none" || pending.Count == 0) return (byte[])image.Clone();
            // "stale:...": a truncation never reached the device, later writes did.
            var stale = variant.StartsWith("stale:");
            if (stale) variant = variant.Substring(6);
            var keep = new HashSet<Event>(stale ? Enumerable.Empty<Event>() : pending.Where(e => e.Length != null));
            var torn = (Event)null;
            switch (variant)
            {
                case "all": keep.UnionWith(writes); break;
                case "last": if (writes.Count > 0) keep.Add(writes[writes.Count - 1]); break;
                case "first-lost": keep.UnionWith(writes.Skip(1)); break;
                case "torn-last":
                case "torn64-last":
                    keep.UnionWith(writes.Take(writes.Count - 1));
                    torn = writes.LastOrDefault();
                    break;
                default:
                    // "only:N": one pending write alone reached the device.
                    var index = int.Parse(variant.Substring(5));
                    if (index < writes.Count) keep.Add(writes[index]);
                    break;
            }
            var stream = new MemoryStream();
            stream.Write(image, 0, image.Length);
            foreach (var e in pending.Where(keep.Contains)) Apply(stream, e, e.Bytes?.Length ?? 0);
            if (torn != null) Apply(stream, torn, Math.Min(variant == "torn64-last" ? 64 : 512, torn.Bytes.Length));
            return stream.ToArray();
        }

        private static void Apply(MemoryStream stream, Event e, int count)
        {
            if (e.Length != null) { stream.SetLength(e.Length.Value); return; }
            if (stream.Length < e.Position) stream.SetLength(e.Position);
            stream.Position = e.Position;
            stream.Write(e.Bytes, 0, count);
        }

        internal static int PendingWrites(List<Event> events, int count, CheckpointModeDevice device)
        {
            var pending = 0;
            foreach (var e in events.Take(count).Where(e => e.Device == device))
                pending = e.Synced != null ? 0 : pending + (e.Bytes != null ? 1 : 0);
            return pending;
        }
    }
}
