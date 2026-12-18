using System;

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

        internal static bool IsRefusedByAnotherProcess(Exception error) =>
            error != null && error.Data[RefusedByAnotherProcessKey] is bool refused && refused;
    }
}
