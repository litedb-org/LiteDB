using System.Linq;
using System.Threading;
using LiteDB.Engine;

namespace LiteDB
{
    internal static class TransactionMonitorExtensions
    {
        /// <summary>
        /// The transaction a test means by "the one of this thread": the running handle's, the thread's
        /// own, or that of its first open reader. The engine never guesses like this: a transaction found
        /// so can belong to another reader or database (#3208).
        /// </summary>
        internal static TransactionService GetThreadTransaction(this TransactionMonitor monitor) =>
            monitor.GetTransaction(false, false, out _) ?? monitor.Transactions.FirstOrDefault(transaction =>
                transaction.Lease.Kind == TransactionOwnerKind.Legacy && ReferenceEquals(transaction.OwnerThread, Thread.CurrentThread));
    }
}
