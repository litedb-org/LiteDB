#if NET8_0_OR_GREATER
using System;
using System.Diagnostics.Tracing;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// One-file Shared WAL events of the <c>LiteDB.Shared</c> event source. An event is raised on
    /// the thread that noticed the condition, while that thread is inside a database call: a
    /// listener must not use the database from its callback.
    /// </summary>
    internal sealed partial class SharedDiagnostics
    {
        internal const int WalHeldByReaderId = 4;

        /// <summary>
        /// A reader keeps the WAL from being emptied: a checkpoint that waited for it found its
        /// snapshot still open, and the WAL has grown to several times its checkpoint size.
        /// Writers continue; the WAL is emptied by the first checkpoint after the reader ends.
        /// </summary>
        /// <param name="fileName">The database file.</param>
        /// <param name="walBytes">Logical size of the WAL now.</param>
        /// <param name="checkpointBytes">The size at which a checkpoint is due (the CHECKPOINT pragma, in bytes).</param>
        /// <param name="heldMilliseconds">For how long this process has seen the same oldest snapshot; the reader is at least this old.</param>
        /// <param name="processId">The process that holds the oldest snapshot, or 0 if it could not be told.</param>
        [Event(WalHeldByReaderId, Level = EventLevel.Warning,
            Message = "WAL of {0} is {1} bytes (checkpoint is due at {2}): a reader of process {4} has held its snapshot for at least {3} ms")]
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
            Justification = "The payload is a string and primitive values; EventSource serializes no object graph for them.")]
        public unsafe void WalHeldByReader(string fileName, long walBytes, long checkpointBytes, long heldMilliseconds, int processId)
        {
            if (!this.IsEnabled()) return;
            fileName = fileName ?? "";
            fixed (char* name = fileName)
            {
                var data = stackalloc EventData[5];
                data[0] = new EventData { DataPointer = (IntPtr)name, Size = (fileName.Length + 1) * sizeof(char) };
                data[1] = new EventData { DataPointer = (IntPtr)(&walBytes), Size = sizeof(long) };
                data[2] = new EventData { DataPointer = (IntPtr)(&checkpointBytes), Size = sizeof(long) };
                data[3] = new EventData { DataPointer = (IntPtr)(&heldMilliseconds), Size = sizeof(long) };
                data[4] = new EventData { DataPointer = (IntPtr)(&processId), Size = sizeof(int) };
                this.WriteEventCore(WalHeldByReaderId, 5, data);
            }
        }
    }
}
#endif
