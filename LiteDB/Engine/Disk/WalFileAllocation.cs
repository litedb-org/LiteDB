using System;
using System.IO;
using System.Runtime.InteropServices;

namespace LiteDB.Engine
{
    /// <summary>
    /// Optional WAL extent reservation (Linux fallocate KEEP_SIZE, Windows FileAllocationInfo).
    /// The logical WAL and its compatibility padding stay unchanged; recovery never
    /// interprets capacity as frames. Failure disables this hint and ordinary writes
    /// report I/O errors.
    /// </summary>
    internal sealed class WalFileAllocation
    {
        internal const int ChunkSize = 4 * 1024 * 1024;
        private long _reserved;
        private bool _disabled;

#if NET8_0_OR_GREATER
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
        private delegate int Allocate(int descriptor, int mode, long offset, long length);
        private static readonly Allocate _allocate = Resolve();
        private static readonly bool _windows = IntPtr.Size == 8 && RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        private static Allocate Resolve()
        {
            if (IntPtr.Size != 8 || !RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return null;
            var name = NativeLibc.LibraryName;
            if (name == null || !NativeLibrary.TryLoad(name, out var library)) return null;
            if (NativeLibrary.TryGetExport(library, "fallocate", out var address))
                return Marshal.GetDelegateForFunctionPointer<Allocate>(address);
            NativeLibrary.Free(library);
            return null;
        }

        private const int FileAllocationInfo = 5;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
            int infoClass, ref long allocationSize, int size);
#endif

        internal void Reserve(Stream stream, long end)
        {
#if NET8_0_OR_GREATER
            if (_disabled || end <= _reserved || stream.GetType() != typeof(FileStream)) return;
            if (_allocate == null && !_windows) return;
            var file = (FileStream)stream;
            var target = checked((end + ChunkSize - 1) / ChunkSize * ChunkSize);
            var handle = file.SafeFileHandle;
            var added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                if (_allocate != null)
                {
                    // FALLOC_FL_KEEP_SIZE: reserve extents, including beyond EOF,
                    // without creating a logical tail or changing existing bytes.
                    if (_allocate(handle.DangerousGetHandle().ToInt32(), 1, _reserved, target - _reserved) != 0)
                        _disabled = true;
                    else _reserved = target;
                }
                else if (!ReserveWindows(handle, target)) _disabled = true;
            }
            finally { if (added) handle.DangerousRelease(); }
#endif
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// An allocation size below the end of file truncates on Windows, unlike KEEP_SIZE.
        /// Never request less than the file's current end (read from the handle, not the
        /// stream's cached view), so the hint can only add capacity beyond EOF. The WAL
        /// writer lock excludes other writers of this file while it runs.
        /// </summary>
        private bool ReserveWindows(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long target)
        {
            long eof;
            // A failed probe disables the hint; the write that follows reports its own error.
            try { eof = RandomAccess.GetLength(handle); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return false; }
            if (eof >= target)
            {
                _reserved = target;
                return true;
            }
            var size = target;
            if (!SetFileInformationByHandle(handle, FileAllocationInfo, ref size, sizeof(long))) return false;
            // A filter that mapped allocation onto EOF would leave a zero tail that recovery
            // reads as frames. Refuse the write instead of continuing past it.
            long after;
            try { after = RandomAccess.GetLength(handle); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                _disabled = true;
                throw new IOException("Cannot verify the WAL end of file after reserving its extents.", error);
            }
            if (after != eof)
            {
                _disabled = true;
                throw new IOException($"Reserving WAL extents moved its end of file from {eof} to {after}.");
            }
            _reserved = target;
            return true;
        }
#endif

        internal void Reset() => _reserved = 0;

        /// <summary>Whether a failure turned the hint off for this stream.</summary>
        internal bool Disabled => _disabled;
    }
}
