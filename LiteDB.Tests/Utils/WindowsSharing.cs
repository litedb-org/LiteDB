#if DEBUG || TESTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using LiteDB.Engine;
using LiteDB.Utils;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Tests
{
    /// <summary>
    /// The sharing rules of Windows for the files of one database, on every platform: an open is refused
    /// while another handle is open and one of the two does not allow the other. On Windows the system
    /// decides itself.
    /// </summary>
    internal sealed class WindowsSharing : IDisposable
    {
        private static readonly bool Real = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private readonly string _data, _log;
        private readonly List<Entry> _entries = new List<Entry>();

        private sealed class Entry
        {
            internal string Path;
            internal FileAccess Access;
            internal FileShare Share;
            internal FileStream Stream;
            internal int Thread, Syncs;
            // Closing the stream does not close the file while a sync still uses its handle.
            internal bool Closed => Stream != null && !Stream.CanRead && Syncs == 0;
        }

        internal WindowsSharing(string filename)
        {
            _data = filename;
            _log = FileHelper.GetLogFile(filename);
            FileStreamFactory.AroundOpen = this.Open;
        }

        public void Dispose() => FileStreamFactory.AroundOpen = null;

        /// <summary>Keep the writer of the log in use, as a device sync does, while <paramref name="action"/> runs.</summary>
        internal void InLogSync(Action action)
        {
            Entry log;
            SafeFileHandle handle;
            var added = false;
            lock (_entries)
            {
                log = _entries.Single(x => x.Path == _log && !x.Closed && (x.Access & FileAccess.Write) != 0);
                handle = log.Stream.SafeFileHandle;
                handle.DangerousAddRef(ref added);
                log.Syncs++;
            }
            try { action(); }
            finally
            {
                lock (_entries)
                {
                    handle.DangerousRelease();
                    log.Syncs--;
                }
            }
        }

        private void Open(string path, FileAccess access, FileShare share, FileStream stream)
        {
            if (path != _data && path != _log) return;
            var thread = Environment.CurrentManagedThreadId;
            lock (_entries)
            {
                if (stream != null)
                {
                    _entries.Last(x => x.Stream == null && x.Thread == thread).Stream = stream;
                    return;
                }
                // Also an earlier open of this thread that failed.
                _entries.RemoveAll(x => x.Closed || x.Stream == null && x.Thread == thread);
                if (!Real && _entries.Any(x => x.Path == path &&
                    (((int)x.Access & ~(int)share) != 0 || ((int)access & ~(int)x.Share) != 0)))
                    throw new IOException($"The process cannot access the file '{path}' because it is being used by another process.", unchecked((int)0x80070020));
                _entries.Add(new Entry { Path = path, Access = access, Share = share, Thread = thread });
            }
        }
    }
}
#endif
