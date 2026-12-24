using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    /// <summary>
    /// Transaction read leases can be released by a cursor-disposal thread.
    /// Exclusive operations remain owned by the thread performing the checkpoint.
    /// </summary>
    internal sealed class TransactionGate : IDisposable
    {
        // Only entering may end by an interrupt, and then it has taken nothing.
        private readonly object _sync = new object();
        // A cursor can outlive its originating thread. Numeric managed IDs can
        // be recycled after that thread is collected, so retain its identity
        // until the last lease is released, including release on another thread.
        private readonly Dictionary<object, int> _readers = new Dictionary<object, int>(ReferenceOwnerComparer.Instance);
        private int _readerCount;
        private Thread _writer;
        private int _waitingWriters;
        private bool _disposed;
#if DEBUG || TESTING
        // Called under the gate's monitor when an exclusive caller starts waiting for admission.
        internal Action ExclusiveWaitBegun;
#endif

        public bool IsReadLockHeld
        {
            get { using (UninterruptedLock.Enter(_sync)) return _readers.ContainsKey(Thread.CurrentThread); }
        }

        public bool IsWriteLockHeld
        {
            get { using (UninterruptedLock.Enter(_sync)) return _writer == Thread.CurrentThread; }
        }

        public int CurrentReadCount
        {
            get { using (UninterruptedLock.Enter(_sync)) return _readerCount; }
        }

        public int RecursiveReadCount
        {
            get
            {
                using (UninterruptedLock.Enter(_sync)) return _readers.TryGetValue(Thread.CurrentThread, out var count) ? count : 0;
            }
        }

        public bool TryEnterReadLock(TimeSpan timeout) => TryEnterReadLock(timeout, Thread.CurrentThread);

        internal bool HasReadLease(object owner)
        {
            using (UninterruptedLock.Enter(_sync)) return _readers.ContainsKey(owner);
        }

        internal bool TryEnterReadLock(TimeSpan timeout, object owner)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            var elapsed = Stopwatch.StartNew();
            var thread = owner;
            lock (_sync)
            {
                ThrowIfDisposed();
                while (_writer != null || (_waitingWriters != 0 && !_readers.ContainsKey(thread)))
                {
                    if (!Wait(timeout, elapsed)) return false;
                }
                _readers.TryGetValue(thread, out var count);
                _readers[thread] = count + 1;
                _readerCount++;
                return true;
            }
        }

        public void ExitReadLock(object owner)
        {
            using (UninterruptedLock.Enter(_sync))
            {
                // Transactions created within an exclusive operation do not take
                // separate leases. Disposal after engine shutdown is also harmless.
                if (_writer == owner || !_readers.TryGetValue(owner, out var count)) return;
                if (count == 1) _readers.Remove(owner);
                else _readers[owner] = count - 1;
                _readerCount--;
                Monitor.PulseAll(_sync);
            }
        }

        public bool TryEnterWriteLock(TimeSpan timeout)
        {
            var elapsed = Stopwatch.StartNew();
            var thread = Thread.CurrentThread;
            lock (_sync)
            {
                ThrowIfDisposed();
                if (_readers.ContainsKey(thread))
                {
                    Reachability.Sometimes("refusal:reader-upgrade-to-exclusive");
                    throw new LockRecursionException("Cannot enter exclusive mode inside a transaction.");
                }
                _waitingWriters++;
#if DEBUG || TESTING
                if (_writer != null || _readerCount != 0) ExclusiveWaitBegun?.Invoke();
#endif
                try
                {
                    while (_writer != null || _readerCount != 0)
                    {
                        if (!Wait(timeout, elapsed)) return false;
                    }
                    _writer = thread;
                    return true;
                }
                finally
                {
                    _waitingWriters--;
                    Monitor.PulseAll(_sync);
                }
            }
        }

        public bool TryEnterWriteLock(int milliseconds) => TryEnterWriteLock(TimeSpan.FromMilliseconds(milliseconds));

        public void ExitWriteLock()
        {
            using (UninterruptedLock.Enter(_sync))
            {
                if (_writer != Thread.CurrentThread) throw new SynchronizationLockException();
                _writer = null;
                Monitor.PulseAll(_sync);
            }
        }

        private bool Wait(TimeSpan timeout, Stopwatch elapsed)
        {
            foreach (var owner in _readers.Keys)
                if (TransactionContext.IsExecutingOwner(owner)) throw new TransactionWaitRefusedException(null);
            var remaining = timeout - elapsed.Elapsed;
            var budget = TransactionWaitBudget.Remaining(timeout);
            if (budget < remaining) remaining = budget;
            if (remaining <= TimeSpan.Zero) return false;
            TransactionWaitBudget.Wait(_sync, remaining);
            ThrowIfDisposed();
            return true;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(TransactionGate));
        }

        public void Dispose()
        {
            using (UninterruptedLock.Enter(_sync))
            {
                _disposed = true;
                _readers.Clear();
                _readerCount = 0;
                Monitor.PulseAll(_sync);
            }
        }
    }
}
