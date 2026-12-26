using LiteDB.Client.Shared;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        private System.Threading.Thread _disposeAfterCall;
        // The thread of each retained Read that runs, under _useLock.
        private readonly System.Collections.Generic.List<System.Threading.Thread> _retainedReads = new System.Collections.Generic.List<System.Threading.Thread>();

        /// <summary>
        /// Whether the calling thread is inside a retained Read, so in a callback of it: a pin does not close before
        /// that Read has returned.
        /// </summary>
        private bool InRetainedRead()
        {
            using (UninterruptedLock.Enter(_useLock)) return _retainedReads.Contains(System.Threading.Thread.CurrentThread);
        }

        /// <summary>As <see cref="SharedMutexPin.CanWaitFrom"/>, for a retained Read of the calling thread too.</summary>
        private bool CanWaitFor(SharedMutexPin pin) => pin.CanWaitFrom(System.Threading.Thread.CurrentThread) && !this.InRetainedRead();

        /// <summary>
        /// A callback of a retained Read has stopped the core, and this is its next write. The pin keeps the mutex until
        /// that Read has returned, so another one would never get it.
        /// </summary>
        private void RefuseBesideStoppedRead(SharedMutexPin pin)
        {
            if (pin == null || !pin.Forced || !this.InRetainedRead()) return;
            if (System.Threading.Volatile.Read(ref _disposed) != 0) throw RefusedAfterDispose();
            _engine?.ThrowIfHandleUnavailable();
            throw LiteException.EngineDisposed();
        }

        // A streamed retained reader executes user transforms after Query returned.
        // Count the complete Read just like a public operation, under the same gate
        // that orders holder teardown. Its existing native hold protects storage.
        private bool ReadRetained(IBsonDataReader reader, SharedMutexPin use, int generation) => this.Call(() =>
        {
            using (UninterruptedLock.Enter(_useLock))
            {
                if ((use != null && !ReferenceEquals(_pin, use)) ||
                    (use == null && generation != _owner.Generation))
                    throw new System.ObjectDisposedException(nameof(SharedDataReader));
                this.AdmitLocked();
                _retainedReads.Add(System.Threading.Thread.CurrentThread);
            }
            try { return reader.Read(); }
            finally
            {
                try
                {
                    // Reconcile while this read still excludes holder teardown. A
                    // stopped pin must drain after the read admission is returned;
                    // waiting here would wait for our own finally to finish.
                    this.ReconcileTransaction(waitForStopped: false);
                }
                finally
                {
                    using (UninterruptedLock.Enter(_useLock))
                    {
                        _retainedReads.Remove(System.Threading.Thread.CurrentThread);
                        System.Threading.Monitor.PulseAll(_useLock);
                    }
                }
            }
        });

        // All admitted operations have drained. Native ownership and the facade's
        // participant edge survive core close, including its publication callbacks.
        private void DisposeOwnedResources()
        {
            var closed = false;
            try
            {
                this.AtOwnershipStage("before-connection-close");
                using (this.OwnershipFrame(() => _owner.IsHeld))
                using (UninterruptedLock.Enter(_useLock))
                {
                    var engine = _engine;
                    _engine = null;
                    try
                    {
                        if (engine != null)
                        {
                            closed = true;
                            this.CloseRetainedCore(engine, final: true);
                        }
                    }
                    finally
                    {
                        try { this.CloseMutexSnapshotsLocked(); }
                        finally { _databaseUsers = 0; }
                    }
                }
            }
            finally
            {
                try
                {
                    this.EndTransaction(releaseHold: false);
                    _owner.ReleaseAll();
                    if (!closed) this.CheckpointOnDispose();
                }
                finally
                {
                    try { _handles?.Dispose(); }
                    finally
                    {
                        try { _readers.Dispose(); }
                        finally
                        {
                            _owner.WaitForRelease();
                            try { this.DisposeCoordination(); }
                            finally { _admission?.Dispose(); }
                        }
                    }
                }
            }
        }
    }
}
