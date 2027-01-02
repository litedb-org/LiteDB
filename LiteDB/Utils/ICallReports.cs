using LiteDB.Engine;
using System;

namespace LiteDB.Utils
{
    /// <summary>
    /// An engine or a reader that keeps the last failed call of each thread, for the ends of the results and transaction
    /// handles around it. It does not see what fails in the client, such as a document that does not fit a class (#2803).
    /// </summary>
    internal interface ICallReports
    {
        /// <summary>A call of this engine, or the use of this result, failed outside of it with <paramref name="error"/>.</summary>
        void Failed(Exception error);
    }

    internal static class CallReports
    {
        internal static void Report(this ILiteEngine engine, Exception error) => (engine as ICallReports)?.Failed(error);
    }
}
