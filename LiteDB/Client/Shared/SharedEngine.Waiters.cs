using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        // Threads of this instance blocked on the mutex. A pin ends for them and no new
        // pin starts: a one-shot release request is lost when the owner re-pins first.
        private int _mutexWaiters;
        // How many of them have ended their wait, ever.
        private long _mutexWaitersGone;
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
                using (UninterruptedLock.Enter(_snapshotGate)) request = (MappedReads?.RequestWriterTurn(System.Environment.TickCount64) ??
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
            // Read once: a call that Dispose refused ends up here while Dispose detaches the participant.
            var reads = MappedReads;
            if (reads != null) reads.EndWriterTurn(request);
            else _coordination?.EndWriterTurn(request);
        }
#endif

        // What the open of the engine is told about its wait for readers of a 5.x log, and answers.
        // One at a time: every open owns the mutex.
        private readonly Engine.ConversionWait _conversionWait = new Engine.ConversionWait();

        // The refusal of this thread's last open because of such a reader. Compared by reference, once: the
        // same error out of a nested call must not repeat the outer operation, which has already begun.
        [System.ThreadStatic] private static System.Exception _readerRefusal;

        /// <summary>A final close takes only what is free: this connection has nothing of its own to lose.</summary>
        private void BeginConversionWait(bool final) => _conversionWait.Begin(final ? 0 : Engine.ConversionTurns.Take());

        private void EndConversionWait(System.Exception error, bool final)
        {
            _readerRefusal = !final && _conversionWait.ReaderOpen && !_conversionWait.Exhausted ? error : null;
#if NET8_0_OR_GREATER
            // Opened again, it is still one operation: a one-shot connection creates no coordination
            // files, whose syncs could take longer than the whole wait.
            if (_readerRefusal != null && _coordination == null) _coordinationDemand--;
#endif
        }

        private static bool IsReaderRefusal(System.Exception error)
        {
            if (!ReferenceEquals(error, _readerRefusal)) return false;
            _readerRefusal = null;
            return true;
        }

        private bool HasMutexWaiters() => Volatile.Read(ref _mutexWaiters) > 0;

        private void AddMutexWaiter()
        {
            using (UninterruptedLock.Enter(_waitersLock)) _mutexWaiters++;
        }

        private void RemoveMutexWaiter()
        {
            using (UninterruptedLock.Enter(_waitersLock))
            {
                _mutexWaiters--;
                _mutexWaitersGone++;
                Monitor.PulseAll(_waitersLock);
            }
        }

        /// <summary>
        /// Block until as many threads of this instance as wait for the mutex now have ended their wait. Not until
        /// none waits: with several threads that read all the time somebody always does.
        /// </summary>
        private void WaitForMutexWaiters()
        {
            using (UninterruptedLock.Enter(_waitersLock))
            {
                var gone = _mutexWaitersGone + _mutexWaiters;
                while (_mutexWaitersGone < gone)
                {
                    var remaining = Engine.TransactionWaitBudget.Remaining(System.TimeSpan.FromDays(20));
                    if (remaining <= System.TimeSpan.Zero) throw LiteException.LockTimeout("Shared pin waiters", Engine.TransactionWaitBudget.Timeout(System.TimeSpan.FromSeconds(60)));
                    Engine.TransactionWaitBudget.Wait(_waitersLock, remaining);
                }
            }
        }
    }
}
