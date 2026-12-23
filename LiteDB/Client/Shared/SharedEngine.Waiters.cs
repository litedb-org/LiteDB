using System.Threading;
using LiteDB.Client.Shared;

namespace LiteDB
{
    public partial class SharedEngine
    {
        // The last open could not convert a 5.x file because of an open reader, after waiting for it.
        private bool _conversionRefused;

        // Threads of this instance blocked on the mutex. A pin ends for them and no new
        // pin starts: a one-shot release request is lost when the owner re-pins first.
        private int _mutexWaiters;
        private readonly object _waitersLock = new object();
#if NET8_0_OR_GREATER
        private long _writerRequest;
#endif

        /// <summary>
        /// Enter the connection's mutex ownership, counted as a waiter meanwhile so that
        /// any pin of this instance, including one started after this call, ends for it.
        /// </summary>
        private bool EnterOwner(bool scoped = false, bool writing = false)
        {
            this.ThrowIfForeignLocalTransaction();
            if (_owner.IsOwnedByCurrentThread) return _owner.Enter(scoped);
            // Refuse before waiting at the gate too: another thread of this connection can
            // hold it only while it waits for the same native mutex.
            this.ThrowIfCallerRetainsOwnership();
            // So can another connection's BeginTrans on this thread, which only this thread can complete.
            if (SharedTransactionOwnership.IsHeldByOther(_mutexName, this, Thread.CurrentThread))
                throw ForeignLocalTransaction();
#if NET8_0_OR_GREATER
            long request = 0;
            if (writing)
                lock (_snapshotGate) request = (MappedReads?.RequestWriterTurn(System.Environment.TickCount64) ??
                    _coordination?.RequestWriterTurn(System.Environment.TickCount64) ?? 0);
#endif
            this.AddMutexWaiter();
            try
            {
                bool abandoned;
                // The writer request holds a participant reference while this waits; Dispose ends the wait.
                using (this.EnterAcquiring())
                using (this.RequestMappedTurn()) abandoned = _owner.Enter(scoped);
#if NET8_0_OR_GREATER
                // A queued writer must not replace the current owner's local token.
                if (writing) Interlocked.Exchange(ref _writerRequest, request);
#endif
                return abandoned;
            }
            catch
            {
#if NET8_0_OR_GREATER
                this.EndWriterTurn(request);
#endif
                throw;
            }
            finally
            {
                this.RemoveMutexWaiter();
            }
        }

        private void StartWriterPressure()
        {
#if NET8_0_OR_GREATER
            // Called only under ownership, including nested writes after a read-only
            // BeginTrans. Page disposal serializes internally; avoid snapshotGate
            // here because engine opening can already hold useLock.
            if (Interlocked.Read(ref _writerRequest) == 0)
                Interlocked.Exchange(ref _writerRequest,
                    (MappedReads?.RequestWriterTurn(System.Environment.TickCount64) ??
                    _coordination?.RequestWriterTurn(System.Environment.TickCount64) ?? 0));
#endif
        }

        private void EndWriterPressure()
        {
#if NET8_0_OR_GREATER
            // Page disposal serializes with this call. Do not take snapshotGate
            // while closing an engine under useLock (admission takes them in reverse).
            this.EndWriterTurn(Interlocked.Exchange(ref _writerRequest, 0));
#endif
        }

#if NET8_0_OR_GREATER
        private void EndWriterTurn(long request)
        {
            if (MappedReads != null) MappedReads.EndWriterTurn(request);
            else _coordination?.EndWriterTurn(request);
        }
#endif

        private bool HasMutexWaiters() => Volatile.Read(ref _mutexWaiters) > 0;

        private void AddMutexWaiter()
        {
            lock (_waitersLock) _mutexWaiters++;
        }

        private void RemoveMutexWaiter()
        {
            lock (_waitersLock)
            {
                if (--_mutexWaiters == 0) Monitor.PulseAll(_waitersLock);
            }
        }

        /// <summary>Block until no thread of this instance waits for the mutex.</summary>
        private void WaitForMutexWaiters()
        {
            lock (_waitersLock)
            {
                while (_mutexWaiters > 0)
                {
                    var remaining = Engine.TransactionWaitBudget.Remaining(System.TimeSpan.FromDays(20));
                    if (remaining <= System.TimeSpan.Zero) throw LiteException.LockTimeout("Shared pin waiters", Engine.TransactionWaitBudget.Timeout(System.TimeSpan.FromSeconds(60)));
                    Engine.TransactionWaitBudget.Wait(_waitersLock, remaining);
                }
            }
        }
    }
}
