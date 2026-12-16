using System;
using System.IO;
using System.Runtime.InteropServices;

namespace LiteDB.Engine
{
    /// <summary>
    /// Optional Linux writeback start (sync_file_range SYNC_FILE_RANGE_WRITE) after every
    /// <see cref="Interval"/> bytes written to an engine-owned plain file. It only asks the
    /// kernel to begin writing dirty pages that a later barrier must write anyway, so the
    /// barrier overlaps less I/O with nothing. It waits for nothing, claims no durability
    /// and changes no barrier, write order or byte: every fsync stays. Failure disables it.
    /// </summary>
    internal sealed class WritebackHint
    {
        internal const long Interval = 4 * 1024 * 1024;
        private const int SYNC_FILE_RANGE_WRITE = 2;
        private long _pending;
        private bool _disabled;

#if NET8_0_OR_GREATER
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
        private delegate int SyncFileRange(int descriptor, long offset, long length, uint flags);
        private static readonly SyncFileRange _start = Resolve();

        private static SyncFileRange Resolve()
        {
            if (IntPtr.Size != 8 || !RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return null;
            var name = NativeLibc.LibraryName;
            if (name == null || !NativeLibrary.TryLoad(name, out var library)) return null;
            if (NativeLibrary.TryGetExport(library, "sync_file_range", out var address))
                return Marshal.GetDelegateForFunctionPointer<SyncFileRange>(address);
            NativeLibrary.Free(library);
            return null;
        }
#endif

        /// <summary>Whether a failure turned the hint off.</summary>
        internal bool Disabled => _disabled;

        /// <summary>Count bytes the caller just wrote through <paramref name="stream"/>.</summary>
        internal void Written(Stream stream, long bytes)
        {
#if NET8_0_OR_GREATER
            if (_disabled || _start == null || stream.GetType() != typeof(FileStream)) return;
            _pending += bytes;
            if (_pending < Interval) return;
            _pending = 0;
            var handle = ((FileStream)stream).SafeFileHandle;
            var added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                // Offset 0, length 0: every dirty page of the file, up to its end.
                if (_start(handle.DangerousGetHandle().ToInt32(), 0, 0, SYNC_FILE_RANGE_WRITE) != 0) _disabled = true;
            }
            finally { if (added) handle.DangerousRelease(); }
#endif
        }
    }
}
