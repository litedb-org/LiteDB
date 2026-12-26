using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Utils;

namespace LiteDB
{
    /// <summary>
    /// The open readers of one handle, used only by the thread that executes its call, and the disposals of
    /// bound objects that wait for that call to return.
    /// </summary>
    internal sealed class HandleReaders
    {
        private readonly HashSet<TransactionReader> _readers = new HashSet<TransactionReader>();

        private readonly object _gate;
        private List<Action> _deferred;

        /// <param name="gate">The handle's own lock, which guards the waiting disposals.</param>
        internal HandleReaders(object gate) { _gate = gate; }

        internal int Count => _readers.Count;

        internal TransactionReader Add(TransactionReader reader)
        {
            _readers.Add(reader);
            return reader;
        }

        internal bool Release(TransactionReader reader)
        {
            reader.Close();
            return _readers.Remove(reader);
        }

        /// <summary>Another thread's call executes: release the object when that call returns.</summary>
        internal void Defer(Action release)
        {
            using (UninterruptedLock.Enter(_gate)) (_deferred ?? (_deferred = new List<Action>())).Add(release);
        }

        internal void DisposeDeferred()
        {
            while (_deferred != null)
            {
                List<Action> pending;
                using (UninterruptedLock.Enter(_gate)) { pending = _deferred; _deferred = null; }
                foreach (var dispose in pending) dispose();
            }
        }

        /// <summary>The handle has completed and its readers are closed.</summary>
        internal void ForgetDeferred()
        {
            using (UninterruptedLock.Enter(_gate)) _deferred = null;
        }

        internal void Close()
        {
            var errors = new List<Exception>();
            foreach (var reader in _readers.ToArray())
                try { reader.Close(); } catch (Exception error) { errors.Add(error); }
            _readers.Clear();
            if (errors.Count != 0) throw new AggregateException(errors);
        }
    }
}
