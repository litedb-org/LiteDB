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
    /// <para>
    /// New readers queue behind a waiting writer. Two kinds do not, because that writer waits for them
    /// already: a thread that holds a lease, and a call that runs inside a transaction handle's call (its
    /// input sequence or mapper) while that handle holds one. The second kind cannot keep the writer out
    /// for good: only a handle whose own lease is older than the wait lets others pass, so the handles that
    /// do are a fixed set, and once their calls have returned nothing passes any more.
    /// </para>
    /// </summary>
    internal sealed class TransactionGate : IDisposable
    {
        // Only entering may end by an interrupt, and then it has taken nothing.
        private readonly object _sync = new object();
        // A cursor can outlive its originating thread. Numeric managed IDs can
        // be recycled after that thread is collected, so retain its identity
        // until the last lease is released, including release on another thread.
        private readonly Dictionary<object, Lease> _readers = new Dictionary<object, Lease>(ReferenceOwnerComparer.Instance);
        private int _readerCount;
        private Thread _writer;
        private int _waitingWriters;
        // Counts the times that a writer began to wait while none did. A lease taken during a wait has its number.
        private int _writerWait;
        private bool _writerWaitRefused;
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
                using (UninterruptedLock.Enter(_sync)) return _readers.TryGetValue(Thread.CurrentThread, out var lease) ? lease.Count : 0;
            }
        }

        public bool TryEnterReadLock(TimeSpan timeout) => TryEnterReadLock(timeout, Thread.CurrentThread);

        internal bool HasReadLease(object owner)
        {
            using (UninterruptedLock.Enter(_sync)) return _readers.ContainsKey(owner);
        }

        /// <summary>
        /// Whether a handle that holds a lease executes a call on this thread. Exclusive access is out of
        /// reach here until that call has returned.
        /// </summary>
        internal bool IsHeldByExecutingHandle
        {
            get { using (UninterruptedLock.Enter(_sync)) return this.HasExecutingReader(beforeWriterWait: false); }
        }

        private bool HasExecutingReader(bool beforeWriterWait)
        {
            foreach (var reader in _readers)
                if ((!beforeWriterWait || reader.Value.WriterWait != _writerWait) &&
                    TransactionContext.IsExecutingOwner(reader.Key)) return true;
            return false;
        }

        internal bool TryEnterReadLock(TimeSpan timeout, object owner)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            var started = Stopwatch.GetTimestamp();
            var thread = owner;
            lock (_sync)
            {
                ThrowIfDisposed();
                while (_writer != null || (_waitingWriters != 0 && !_readers.ContainsKey(thread) &&
                    !this.HasExecutingReader(beforeWriterWait: true)))
                {
                    if (!Wait(timeout, started)) return false;
                }
                if (!_readers.TryGetValue(thread, out var lease)) lease.WriterWait = _writerWait;
                lease.Count++;
                _readers[thread] = lease;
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
                if (_writer == owner || !_readers.TryGetValue(owner, out var lease)) return;
                if (--lease.Count == 0) _readers.Remove(owner);
                else _readers[owner] = lease;
                _readerCount--;
                Monitor.PulseAll(_sync);
            }
        }

        internal void RefuseWriterWait(bool refuse)
        {
            using (UninterruptedLock.Enter(_sync))
            {
                _writerWaitRefused = refuse;
                Monitor.PulseAll(_sync);
            }
        }

        /// <param name="timeout">How long to wait for the leases of others.</param>
        /// <param name="refusable">Whether <see cref="RefuseWriterWait"/> ends the wait.</param>
        public bool TryEnterWriteLock(TimeSpan timeout, bool refusable = false)
        {
            var started = Stopwatch.GetTimestamp();
            var thread = Thread.CurrentThread;
            lock (_sync)
            {
                ThrowIfDisposed();
                if (_readers.ContainsKey(thread))
                {
                    Reachability.Sometimes("refusal:reader-upgrade-to-exclusive");
                    throw new LockRecursionException("Cannot enter exclusive mode inside a transaction.");
                }
                if (_waitingWriters++ == 0) _writerWait++;
#if DEBUG || TESTING
                if (_writer != null || _readerCount != 0) ExclusiveWaitBegun?.Invoke();
#endif
                try
                {
                    while (_writer != null || _readerCount != 0)
                    {
                        if (refusable && _writerWaitRefused) throw LiteException.EngineDisposed();
                        if (!Wait(timeout, started)) return false;
                    }
                    // Also when the last lease was given back before this thread woke up.
                    if (refusable && _writerWaitRefused) throw LiteException.EngineDisposed();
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

        private bool Wait(TimeSpan timeout, long started)
        {
            if (this.HasExecutingReader(beforeWriterWait: false)) throw new TransactionWaitRefusedException(null);
            var elapsed = Stopwatch.GetTimestamp() - started;
            var remaining = timeout - TimeSpan.FromTicks((long)(elapsed * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));
            var budget = TransactionWaitBudget.Remaining(timeout);
            if (budget < remaining) remaining = budget;
            if (remaining <= TimeSpan.Zero) return false;
            TransactionWaitBudget.Wait(_sync, remaining);
            ThrowIfDisposed();
            return true;
        }

        private struct Lease
        {
            internal int Count;
            internal int WriterWait;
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
