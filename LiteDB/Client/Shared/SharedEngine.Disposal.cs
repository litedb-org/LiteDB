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
        private int _retainedReads;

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
                _retainedReads++;
            }
            System.Exception failure = null;
            try { return reader.Read(); }
            catch (System.Exception error) { failure = error; throw; }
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
                        _retainedReads--;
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
            ends.Run(() =>
            {
                this.EndTransaction(releaseHold: false);
                _owner.ReleaseAll();
                if (!closed) this.CheckpointOnDispose();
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

        /// <summary>Steps that all run. The first error is thrown at the end, and carries the last of the others (#2803).</summary>
        private sealed class CleanupSteps
        {
            private Exception _first;

            internal void Run(Action step)
            {
                try { step(); }
                catch (Exception error)
                {
                    if (_first == null) _first = error;
                    else _first.Attach(SecondaryFailure.SharedRelease, error);
                }
            }

            internal void ThrowFirst()
            {
                if (_first != null) ExceptionDispatchInfo.Capture(_first).Throw();
            }
        }
    }
}
