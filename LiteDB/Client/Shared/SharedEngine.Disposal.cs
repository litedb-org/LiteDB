using System;
using System.Runtime.ExceptionServices;
using LiteDB.Client.Shared;
using LiteDB.Engine;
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
            System.Exception failure = null;
            try { return reader.Read(); }
            catch (System.Exception error) when (error.Note(out failure)) { throw; }
            finally
            {
                try
                {
                    // Reconcile while this read still excludes holder teardown. A
                    // stopped pin must drain after the read admission is returned;
                    // waiting here would wait for our own finally to finish.
                    this.ReconcileTransaction(waitForStopped: false);
                }
                catch (System.Exception cleanup) when (failure != null) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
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
            var ends = new CleanupSteps();
            ends.Run(() =>
            {
                this.AtOwnershipStage("before-connection-close");
                using (this.OwnershipFrame(() => _owner.IsHeld))
                using (UninterruptedLock.Enter(_useLock))
                {
                    var engine = _engine;
                    _engine = null;
                    if (engine != null)
                    {
                        closed = true;
                        ends.Run(() => this.CloseRetainedCore(engine, final: true));
                    }
                    ends.Run(this.CloseMutexSnapshotsLocked);
                    _databaseUsers = 0;
                }
            });
            var ended = false;
            ends.Run(() =>
            {
                this.EndTransaction(releaseHold: false);
                ended = true;
            });
            ends.Run(() =>
            {
                _owner.ReleaseAll();
                // Both steps share one time limit.
                var waited = System.Diagnostics.Stopwatch.StartNew();
                if (!closed && ended) ends.Run(() => this.CheckpointOnDispose(waited));
                // Last: a checkpoint can replace the marked header by the one of the log
                if (ended) this.ConfirmDamageOnDispose(waited);
            });
            ends.Run(() => _handles?.Dispose());
            ends.Run(_readers.Dispose);
            ends.Run(_owner.WaitForRelease);
            ends.Run(this.DisposeCoordination);
            ends.Run(() => _admission?.Dispose());
            ends.ThrowFirst();
        }

        /// <summary>The rest of a Dispose whose first step failed with <paramref name="failure"/>, which the caller throws.</summary>
        private void DisposeAfter(Exception failure)
        {
            try
            {
                this.WaitForAdmittedCalls();
                this.DisposeOwnedResources();
            }
            catch (Exception cleanup) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
        }
    }
}
