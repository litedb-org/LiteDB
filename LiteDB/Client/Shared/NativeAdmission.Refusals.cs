using System;
using System.IO;

namespace LiteDB.Client.Shared
{
    internal sealed partial class NativeAdmission
    {
        private const string RefusedByAnotherProcessKey = "LiteDB.Shared.RefusedByAnotherProcess";

        /// <summary>
        /// Marks a refusal that another process may cause, which a process that only lingers on the
        /// database can lift by leaving (Shared linger exclusive handoff). A refusal whose holder is this
        /// process (<see cref="LocalConflictException"/>) is never marked.
        /// </summary>
        internal static Exception MarkRefusedByAnotherProcess(Exception error)
        {
            error.Data[RefusedByAnotherProcessKey] = true;
            return error;
        }

        private static Exception RefusedByOther(AdmissionConflictException error, DatabaseFileLock file) =>
            MarkRefusedByAnotherProcess(new IOException("Database admission refused: another process holds incompatible Direct/Shared access. " +
                (file?.FolderKeyed == true ? FolderRule + "; another process has a database in this directory open. " : "") + error.Message, error));

        // The holder is this process: say so, never "another process".
        private static IOException RefusedByThisProcess(LocalConflictException error) =>
            new IOException("Database admission refused: this process still has the database open in another mode or " +
                "under another path (a connection, an open result, or a Shared close still finishing after Dispose). " + error.Message, error);

        internal static bool IsRefusedByAnotherProcess(Exception error) =>
            error != null && error.Data[RefusedByAnotherProcessKey] is bool refused && refused;

        /// <summary>The path under which a one-file Shared participant of this process holds the file that an open
        /// at another path was refused, or null for any other error: the file was moved, or it is an alias.</summary>
        internal static string PreviousPath(Exception error) => (error.InnerException as LocalConflictException)?.PreviousPath;

        /// <summary>For a file another process holds: nothing at its new name leads to a process that only lingers.</summary>
        internal const string MovedFileHint = "If the file was moved or renamed, a process that closed it can still linger on its previous name " +
            "for up to its linger time (shared linger, default 1000 ms): in that process call LiteDatabase.ReleaseAllIdle() before the move, " +
            "or set shared linger=0.";
    }
}
