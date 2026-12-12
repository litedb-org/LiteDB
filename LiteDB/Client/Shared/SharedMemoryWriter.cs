#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    // Main ownership precedes this gate and WRITE. Failed publications remain
    // fenced until an independently opened, synced core repairs the authority.
    internal sealed class SharedMemoryWriter
    {
        private readonly SharedMemoryAuthority Authority;
        private readonly object _writerGate = new object();
        private Thread _writerThread;
        private int _writerDepth;
        private bool _openFence, _uncertain, _borrowedWrite;
        // The publication was healthy at Enter and nothing this tenure signalled can have
        // changed storage since: a refused open may restore it (see Exit).
        private bool _restorable;
        private int _structuralDepth;
        private long _writerMarker;
        private EngineState _state;
        internal long Tenure { get; private set; }
        internal void BindState(EngineState state, long tenure)
        {
            lock (_writerGate)
                if (_writerDepth != 0 && Tenure == tenure) _state = state;
        }
        internal void Stopped(long tenure)
        {
            lock (_writerGate)
                if (_writerDepth != 0 && Tenure == tenure) FenceUncertain();
        }
        internal SharedMemoryWriter(SharedMemoryAuthority authority) => Authority = authority;
        internal int[] Scan(bool skipFree = false)
        {
            lock (_writerGate) return SharedMemoryReaderTable.Scan(Authority, _writerDepth != 0 && !_uncertain, skipFree);
        }
        /// <summary>
        /// The lease scan that decides a truncation next to attached processes: refused (null)
        /// unless this process holds WRITE and its fence is open when the scan starts. Only this
        /// writer can close that fence, so it stays open for the whole scan.
        /// </summary>
        internal int[] ScanFenced(bool skipFree)
        {
            lock (_writerGate)
            {
                if (_writerDepth == 0 || _uncertain ||
                    (Authority.Map.Load(SharedMemoryLayout.Control + 8) & 1) == 0) return null;
                SharedMemoryReaderTable.PublishStage("fenced-scan");
                return SharedMemoryReaderTable.Scan(Authority, allowWriterFence: true, skipFree);
            }
        }
        public void ValidateWrite()
        {
            lock (_writerGate) { EnsureWriter(); _restorable = false; }
        }
        public void FenceUncertain()
        {
            lock (_writerGate)
            {
                _uncertain = true;
                _restorable = false;
                BeginFence();
                Authority.Map.Store(SharedMemoryLayout.FastAdmissionDisabled, 1);
                SharedMemoryReaderTable.PublishStage("fast-admission-disabled");
                Authority.Map.Store(SharedMemoryLayout.RecoveryOwner, _writerMarker);
                SharedMemoryReaderTable.PublishStage("writer-uncertain");
            }
        }
        /// <summary>
        /// Claim the mapped WRITE byte for the complete lifetime of this process's
        /// writable core.  The named database mutex orders local facades; this byte
        /// makes the same tenure visible to every process and is released only after
        /// its final publication fence is complete.
        /// </summary>
        internal void Enter(bool borrowedWrite = false, bool abandonedOwner = false)
        {
            lock (_writerGate)
            {
                while (_writerDepth != 0 && !ReferenceEquals(_writerThread, Thread.CurrentThread))
                    Monitor.Wait(_writerGate);
                if (_writerDepth != 0)
                {
                    _writerDepth++;
                    return;
                }

                SharedMemoryReaderTable.RequireHeader(Authority, initializing: borrowedWrite);
                if (!borrowedWrite) Authority.Locks.EnterWrite(abandonedOwner);
                _borrowedWrite = borrowedWrite;
                try
                {
                    // Preflight checked counters before publishing partial ownership.
                    var epoch = checked(Authority.Map.Load(SharedMemoryLayout.WriterTenureEpoch) + 1);
                    var sequence = Authority.Map.Load(SharedMemoryLayout.Control + 8);
                    checked { _ = sequence + ((sequence & 1) == 0 ? 2 : 1); }
                    Tenure = epoch;
                    _writerThread = Thread.CurrentThread;
                    _writerDepth = 1;
                    _writerMarker = Marker();
                    _restorable = (sequence & 1) == 0 &&
                        Authority.Map.Load(SharedMemoryLayout.RecoveryOwner) == 0 &&
                        Authority.Map.Load(SharedMemoryLayout.WriterOwner) == 0 &&
                        Authority.Map.Load(SharedMemoryLayout.FastAdmissionDisabled) == 0;
                    BeginFence();
                    Authority.Map.Store(SharedMemoryLayout.WriterTenureEpoch, epoch);
                    SharedMemoryReaderTable.PublishStage("writer-epoch");
                    Authority.Map.Store(SharedMemoryLayout.WriterOwner, _writerMarker);
                    SharedMemoryReaderTable.PublishStage("writer-owner");
                    Authority.Map.Store(SharedMemoryLayout.RecoveryOwner, _writerMarker);
                    SharedMemoryReaderTable.PublishStage("recovery-owner");
                    BeginFence();
                    SharedMemoryReaderTable.PublishStage("writer-begin");
                }
                catch
                {
                    try { if (_writerDepth != 0) FenceUncertain(); }
                    finally { Release(); }
                    throw;
                }
            }
        }

        /// <summary>
        /// End the tenure. <paramref name="unopened"/>: the open fenced by BeginOpenRecovery was
        /// refused before its engine passed credential, collation and settings validation
        /// (EngineSettings.OpenValidated never ran). If the publication was healthy at Enter and no
        /// structural scope or WAL write was signalled since, storage is unchanged: restore that
        /// healthy publication instead of leaving it recovery-fenced (B1-1-01, B1-10-01). An
        /// already uncertain fence is never cleared here.
        /// </summary>
        internal void Exit(bool publish, bool unopened = false)
        {
            lock (_writerGate)
            {
                if (_writerDepth == 0) return;
                if (!ReferenceEquals(_writerThread, Thread.CurrentThread) && _writerDepth > 1)
                    throw new InvalidOperationException("Shared mapped writer tenure ended on a different thread.");
                if (--_writerDepth != 0) return;

                try
                {
                    if (publish && !_uncertain && !_openFence && _structuralDepth == 0)
                    {
                        SharedMemoryReaderTable.RequireHeader(Authority, _borrowedWrite);
                        ClearRecoveryOwner();
                        Authority.Map.Store(SharedMemoryLayout.WriterOwner, 0);
                        EndFence();
                        SharedMemoryReaderTable.PublishStage("writer-end");
                    }
                    else if (unopened && _restorable && _openFence && !_uncertain && _structuralDepth == 0)
                    {
                        SharedMemoryReaderTable.RequireHeader(Authority, _borrowedWrite);
                        _openFence = false;
                        ClearRecoveryOwner();
                        Authority.Map.Store(SharedMemoryLayout.WriterOwner, 0);
                        EndFence();
                        SharedMemoryReaderTable.PublishStage("writer-restored");
                    }
                    else FenceUncertain();
                }
                catch
                {
                    FenceUncertain();
                    throw;
                }
                finally { Release(); }
            }
        }

        private void Release()
        {
            _writerDepth = 0;
            _writerThread = null;
            _writerMarker = 0;
            Tenure = 0;
            _state = null;
            _restorable = false;
            try { if (!_borrowedWrite) Authority.Locks.ExitWrite(); }
            finally { _borrowedWrite = false; Monitor.PulseAll(_writerGate); }
            SharedMemoryReaderTable.PublishStage("write-released");
        }

        internal void BeginOpenRecovery()
        {
            lock (_writerGate)
            {
                EnsureWriter();
                _openFence = true;
                BeginFence();
                Authority.Map.Store(SharedMemoryLayout.RecoveryOwner, _writerMarker);
                SharedMemoryReaderTable.PublishStage("open-begin");
            }
        }

        internal void Opened(int version)
        {
            lock (_writerGate)
            {
                EnsureWriter();
                if (version >= 0) SetVersion(version);
                SharedMemoryReaderTable.PublishStage("open-version");
                var structural = Authority.Map.Load(SharedMemoryLayout.StructuralEpoch);
                if ((structural & 1) != 0)
                    Authority.Map.Store(SharedMemoryLayout.StructuralEpoch, checked(structural + 1));
                SharedMemoryReaderTable.PublishStage("open-structural-repaired");
                _openFence = false;
                _uncertain = false;
                _structuralDepth = 0;
                ClearRecoveryOwner();
                Authority.Map.Store(SharedMemoryLayout.FastAdmissionDisabled, 0);
                SharedMemoryReaderTable.PublishStage("fast-admission-enabled");
                EndFence();
                SharedMemoryReaderTable.PublishStage("open-end");
            }
        }

        private void EnsureWriter()
        {
            if (_writerDepth == 0) throw new InvalidOperationException("Mapped publication requires WRITE ownership.");
            SharedMemoryReaderTable.RequireHeader(Authority, _borrowedWrite);
            // Checkpoint publishes its stop before unwinding structural scopes,
            // and completes teardown only after their locks have been released.
            if (_state != null && (_state.Stopped || _state.WriteFailure != null))
            {
                FenceUncertain();
                _state.ThrowIfStopped();
                _state.RequireNoWriteFailure();
            }
        }

        private void BeginFence()
        {
            var sequence = Authority.Map.Load(SharedMemoryLayout.Control + 8);
            if ((sequence & 1) == 0) Authority.Map.Store(SharedMemoryLayout.Control + 8, checked(sequence + 1));
            SharedMemoryReaderTable.PublishStage("fence-begin");
        }

        private void EndFence()
        {
            var sequence = Authority.Map.Load(SharedMemoryLayout.Control + 8);
            if ((sequence & 1) != 0) Authority.Map.Store(SharedMemoryLayout.Control + 8, checked(sequence + 1));
            SharedMemoryReaderTable.PublishStage("fence-end");
        }

        private void ClearRecoveryOwner()
        {
            Authority.Map.Store(SharedMemoryLayout.RecoveryOwner, 0);
            SharedMemoryReaderTable.PublishStage("recovery-cleared");
        }

        internal void Replaced(int version)
        {
            lock (_writerGate) { EnsureWriter(); SetVersion(version); }
        }

        private void SetVersion(int version)
        {
            var current = Authority.Map.Load(SharedMemoryLayout.CommittedVersion);
            if (version < current)
            {
                Authority.Map.Store(SharedMemoryLayout.ResetEpoch,
                    checked(Authority.Map.Load(SharedMemoryLayout.ResetEpoch) + 1));
                SharedMemoryReaderTable.PublishStage("version-reset");
            }
            Authority.Map.Store(SharedMemoryLayout.CommittedVersion, version);
        }

        private long Marker()
        {
            var bytes = Authority.Incarnation.ToByteArray();
            return BitConverter.ToInt64(bytes, 0) | 1;
        }

        public void StructuralBegin()
        {
            lock (_writerGate)
            {
                EnsureWriter();
                _restorable = false;
                if (_structuralDepth++ != 0) return;
                BeginFence();
                var epoch = Authority.Map.Load(SharedMemoryLayout.StructuralEpoch);
                if ((epoch & 1) == 0) Authority.Map.Store(SharedMemoryLayout.StructuralEpoch, checked(epoch + 1));
                Authority.Map.Store(SharedMemoryLayout.RecoveryOwner, _writerMarker);
                SharedMemoryReaderTable.PublishStage("structural-begin");
            }
        }

        public void StructuralEnd(int version)
        {
            lock (_writerGate)
            {
                EnsureWriter();
                if (_structuralDepth <= 0) throw new InvalidOperationException("Unbalanced Shared mapped structural publication.");
                if (--_structuralDepth != 0) return;
                if (version >= 0 && !_uncertain && !_openFence) SetVersion(version);
                var epoch = Authority.Map.Load(SharedMemoryLayout.StructuralEpoch);
                if ((epoch & 1) != 0) Authority.Map.Store(SharedMemoryLayout.StructuralEpoch, checked(epoch + 1));
                if (!_openFence && !_uncertain)
                {
                    ClearRecoveryOwner();
                    EndFence();
                }
                SharedMemoryReaderTable.PublishStage("structural-end");
            }
        }

        public void SlotReused()
        {
            lock (_writerGate)
            {
                EnsureWriter();
                if (_uncertain) return;
                var ownFence = (Authority.Map.Load(SharedMemoryLayout.Control + 8) & 1) == 0;
                if (ownFence) BeginFence();
                Authority.Map.Store(SharedMemoryLayout.ReuseEpoch,
                    checked(Authority.Map.Load(SharedMemoryLayout.ReuseEpoch) + 1));
                SharedMemoryReaderTable.PublishStage("slot-reused");
                if (ownFence) EndFence();
            }
        }

        public void Committed(int version)
        {
            lock (_writerGate)
            {
                EnsureWriter();
                if (_uncertain) return;
                // A slower completion must not reset the epoch or erase a newer
                // barrier's publication. Resets belong only to recovery/checkpoint.
                if (version < Authority.Map.Load(SharedMemoryLayout.CommittedVersion)) return;
                var ownFence = (Authority.Map.Load(SharedMemoryLayout.Control + 8) & 1) == 0;
                if (ownFence) BeginFence();
                SetVersion(version);
                SharedMemoryReaderTable.PublishStage("commit-version");
                if (ownFence) EndFence();
            }
        }

    }
}
#endif
