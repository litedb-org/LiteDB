using System;
using System.IO;

namespace LiteDB.Engine
{
    /// <summary>
    /// A write or sync that failed. The device is taken as bad: the engine stops, performs no further
    /// write or sync on its handles (after a failed sync it writes once more what that one should have saved, see
    /// DiskService.UnsyncedFiles.cs), and every later operation throws the original failure. A cold
    /// reopen recovers the previously acknowledged state.
    /// </summary>
    internal sealed class WriteFailure
    {
        /// <summary>Exception.Data key: the file ("data" or "log") whose write or sync failed.</summary>
        internal const string FileDataKey = "LiteDB.FailedFile";

        internal WriteFailure(string operation, Exception error, bool walKept)
        {
            this.File = error.Data[FileDataKey] as string;
            this.Cause = error;
            this.Operation = operation;
            this.Error = error.Message;
            this.Time = DateTime.UtcNow;
            this.WalKept = walKept;
        }

        /// <summary>"data", "log", or null when the failure did not say.</summary>
        internal string File { get; }

        internal string Operation { get; }

        /// <summary>The failure itself: a later refusal carries it as its inner exception.</summary>
        internal Exception Cause { get; }

        internal string Error { get; }

        internal DateTime Time { get; }

        /// <summary>The log file still held the WAL when the write failed: nothing it held was removed.</summary>
        internal bool WalKept { get; }

        /// <summary>Name the file whose write or sync failed, unless a deeper failure already did.</summary>
        internal static T InFile<T>(T error, FileOrigin origin) where T : Exception
        {
            if (!error.Data.Contains(FileDataKey)) error.Data[FileDataKey] = origin == FileOrigin.Log ? "log" : "data";
            return error;
        }

        // Not the mark of NativeFileSync.IsFailedSync, which leaves out a full disk and storage that cannot sync.
        private const string SyncDataKey = "LiteDB.SyncStep";

        /// <summary>Exception filter that marks a failed sync and never catches it.</summary>
        internal static bool MarkSync(Exception error)
        {
            error.Data[SyncDataKey] = true;
            return false;
        }

        internal static bool IsSync(Exception error) => error.Data.Contains(SyncDataKey);

        /// <summary>The volume or the user's quota has no space left: a refused write, not a failing device.</summary>
        internal static bool IsDiskFull(Exception error)
        {
            if (!(error is IOException)) return false;
            var code = error.HResult & 0xFFFF;
            return Path.DirectorySeparatorChar == '\\'
                ? code == 0x70 || code == 0x27 // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL
                : code == 28 || code == 122 || code == 69; // ENOSPC; EDQUOT on Linux and macOS
        }

        /// <summary>The user or the volume does not allow writing here: a refused write, not a failing device.</summary>
        internal static bool IsNotPermitted(Exception error)
        {
            if (error is UnauthorizedAccessException) return true;
            if (!(error is IOException)) return false;
            // .NET reports a read-only volume as a plain IOException: ERROR_WRITE_PROTECT, EROFS.
            return (error.HResult & 0xFFFF) == (Path.DirectorySeparatorChar == '\\' ? 19 : 30);
        }

        /// <summary>
        /// The failure names the file whose write or sync failed (<see cref="InFile"/>): it is a write-side
        /// failure, recorded before the stop it causes. A failed read names none.
        /// </summary>
        internal static bool NamesFile(Exception error) => error.Data.Contains(FileDataKey);

        public override string ToString() =>
            $"{this.Operation} failed at {this.Time:yyyy-MM-dd HH:mm:ss} UTC" +
            (this.File == null ? "" : $" on the {this.File} file") + $": {this.Error} " +
            (this.WalKept ? "The log file was kept." : "The log file was empty.");
    }
}
