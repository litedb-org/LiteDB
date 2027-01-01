using System;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    internal partial class TransactionService
    {
        // The public calls that are using this transaction, and whether it was cut off: its facade or
        // engine was disposed. One int, so that entering, leaving and cutting off are ordered: whoever
        // makes it exactly CUT_OFF (no call is left) ends the transaction, and nobody else touches its
        // pages. Before, a Dispose released them under the running call, whose failed assertion then
        // stopped the host for every facade (#3208).
        private const int CUT_OFF = 1 << 30;
        private int _calls;

        /// <summary>
        /// The call that creates this transaction uses it from before its registration.
        /// </summary>
        internal void StartInCall() => _calls = 1;

        /// <summary>
        /// A call starts to use this transaction; false once it is cut off. Every true needs one
        /// <see cref="ExitCall"/>.
        /// </summary>
        internal bool TryEnterCall()
        {
            while (true)
            {
                var calls = Volatile.Read(ref _calls);
                if ((calls & CUT_OFF) != 0) return false;
                if (Interlocked.CompareExchange(ref _calls, calls + 1, calls) == calls) return true;
            }
        }

        /// <summary>
        /// See <see cref="TransactionMonitor.ExitCall"/>.
        /// </summary>
        internal void ExitCall() => _monitor.ExitCall(this);

        /// <summary>
        /// As <see cref="ExitCall()"/>, for a call that ends with <paramref name="failure"/> (null when it
        /// succeeded): when ending a transaction that was cut off fails too, that never replaces the failure.
        /// </summary>
        internal void ExitCall(Exception failure)
        {
            if (failure == null)
            {
                this.ExitCall();
                return;
            }
            try { this.ExitCall(); }
            catch (Exception cleanup) { failure.Attach(SecondaryFailure.StatementRollback, cleanup); }
        }

        /// <summary>
        /// A call stops using this transaction. True when it was cut off and this was its last call,
        /// which then ends it.
        /// </summary>
        internal bool LeaveCall() => Interlocked.Decrement(ref _calls) == CUT_OFF;

        /// <summary>
        /// Admit no further call. True when no call is running: the caller ends the transaction.
        /// Otherwise its last call does.
        /// </summary>
        internal bool CutOff()
        {
            while (true)
            {
                var calls = Volatile.Read(ref _calls);
                if ((calls & CUT_OFF) != 0) return false;
                if (Interlocked.CompareExchange(ref _calls, calls | CUT_OFF, calls) == calls) return calls == 0;
            }
        }

        internal bool IsCutOff => (Volatile.Read(ref _calls) & CUT_OFF) != 0;

        /// <summary>
        /// Cut off with no call left: another thread may still be ending it, but its own thread is free.
        /// </summary>
        internal bool IsAbandoned => Volatile.Read(ref _calls) == CUT_OFF;

        internal void ThrowIfCutOff()
        {
            if (this.IsCutOff) throw LiteException.CallCutOff();
        }

        /// <summary>
        /// The engine is closing while a call uses this transaction. Close its files now; its pages and
        /// its lease stay until that call ends.
        /// </summary>
        internal void AbandonReader() => _reader.Abandon();
    }
}
