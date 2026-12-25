#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // Main ownership precedes this gate and WRITE. Failed publications remain
    // fenced until an independently opened, synced core repairs the authority.
    // A fence set only by commits that opted out of durability (DurableCommits = false)
    // is the one exception: the writer that set it syncs its own WAL and repairs it
    // (RepairOptedOut), as the protected opener would.
    internal sealed class SharedMemoryWriter
    {
        private readonly SharedMemoryAuthority Authority;
        private readonly object _writerGate = new object();
        private Thread _writerThread;
        private int _writerDepth;
        // The fence has a reason per bit: _uncertain for anything that only an independent
        // protected opener may repair (a failure, a stop, a degraded or unverifiable flush),
        // _optedOut for cache-only commits of a healthy writer that opted out of durability.
        private bool _openFence, _uncertain, _optedOut, _borrowedWrite;
        // Moves with every opted-out fence: a repair publishes only if no opted-out commit
        // published its fence after the repair read its version (see RepairOptedOut).
        private long _optOutSerial;
        // The publication was healthy at Enter and nothing this tenure signalled can have
        // changed storage since: a refused open may restore it (see Exit).
        private bool _restorable;
        private int _structuralDepth;
        private long _writerMarker;
        private EngineState _state;
        internal long Tenure { get; private set; }
        internal void BindState(EngineState state, long tenure)
        {
            using (UninterruptedLock.Enter(_writerGate))
                if (_writerDepth != 0 && Tenure == tenure) _state = state;
        }
        internal void Stopped(long tenure)
        {
            using (UninterruptedLock.Enter(_writerGate))
                if (_writerDepth != 0 && Tenure == tenure) FenceUncertain();
        }
        internal SharedMemoryWriter(SharedMemoryAuthority authority) => Authority = authority;
        // Fenced for any reason: nothing this writer publishes may clear the fence.
        private bool Fenced => _uncertain || _optedOut;
        internal int[] Scan(bool skipFree = false)
        {
            using (UninterruptedLock.Enter(_writerGate)) return SharedMemoryReaderTable.Scan(Authority, _writerDepth != 0 && !Fenced, skipFree);
        }
        /// <summary>
        /// The lease scan that decides a truncation next to attached processes: refused (null)
        /// unless this process holds WRITE and its fence is open when the scan starts. Only this
        /// writer can close that fence, so it stays open for the whole scan.
        /// </summary>
        internal int[] ScanFenced(bool skipFree)
        {
            using (UninterruptedLock.Enter(_writerGate))
            {
                if (_writerDepth == 0 || Fenced ||
                    (Authority.Map.Load(SharedMemoryLayout.Control + 8) & 1) == 0) return null;
                SharedMemoryReaderTable.PublishStage("fenced-scan");
                return SharedMemoryReaderTable.Scan(Authority, allowWriterFence: true, skipFree);
            }
        }
        public void ValidateWrite()
        {
            using (UninterruptedLock.Enter(_writerGate)) { EnsureWriter(); _restorable = false; }
        }
        public void FenceUncertain()
        {
            using (UninterruptedLock.Enter(_writerGate))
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
        /// A commit that opted out of durability reached the OS cache only. Fence the publication
        /// as <see cref="FenceUncertain"/> does (odd fence, fast admission disabled, recovery owner),
        /// but record the reason: this writer may repair it itself (<see cref="RepairOptedOut"/>).
        /// </summary>
        public void FenceOptedOut()
        {
            using (UninterruptedLock.Enter(_writerGate))
            {
                _optedOut = true;
                _optOutSerial++;
                _restorable = false;
                BeginFence();
                Authority.Map.Store(SharedMemoryLayout.FastAdmissionDisabled, 1);
                SharedMemoryReaderTable.PublishStage("fast-admission-disabled");
                Authority.Map.Store(SharedMemoryLayout.RecoveryOwner, _writerMarker);
                SharedMemoryReaderTable.PublishStage("writer-opted-out");
            }
        }

        /// <summary>
        /// Nonzero while the fence is set only by opted-out commits of this tenure: no failure, no
        /// stop, no degraded flush, no open or structural scope. Pass it to <see cref="RepairOptedOut"/>.
        /// </summary>
        internal long OptedOutSerial
        {
            get
            {
                using (UninterruptedLock.Enter(_writerGate))
                    return _writerDepth != 0 && _optedOut && !_uncertain && !_openFence && _structuralDepth == 0 ? _optOutSerial : 0;
            }
        }

        /// <summary>
        /// AS2-PERF-01: whether a live reader lease is visible while only this tenure's opted-out
        /// commits fence the publication. The ordinary scan refuses a fenced image; this one reads the
        /// lease slots anyway, because it only ever lets a non-waiting checkpoint attempt skip work a
        /// lease would refuse. A stale or racing answer costs at most one skipped attempt. False
        /// decides nothing; the fence is not changed.
        /// </summary>
        internal bool OptedOutLeaseVisible
        {
            get
            {
                using (UninterruptedLock.Enter(_writerGate))
                {
                    if (_writerDepth == 0 || !_optedOut || _uncertain) return false;
                    var versions = SharedMemoryReaderTable.Scan(Authority, allowWriterFence: true);
                    return versions != null && versions.Length != 0;
                }
            }
        }

        /// <summary>
        /// Q1 (owner decision 2026-12-17): the writer repairs a fence that only its opted-out commits
        /// set. The caller read <paramref name="serial"/>, then the last confirmed
        /// <paramref name="version"/>, then synced the WAL and its directory verifiably: every commit
        /// up to that version is durable. Publish it as the protected opener does, unless anything
        /// set the fence since (another opted-out commit, any other reason): then nothing changes
        /// and the fence stays for a later repair or the next protected opener. Slots reused while
        /// fenced were not counted, so the reuse epoch moves: no snapshot cached before survives.
        /// </summary>
        internal bool RepairOptedOut(long serial, int version)
        {
            using (UninterruptedLock.Enter(_writerGate))
            {
                EnsureWriter();
                if (serial == 0 || serial != _optOutSerial || !_optedOut || _uncertain || _openFence || _structuralDepth != 0)
                    return false;
                // A repair never lowers the published version: only recovery and checkpoint reset it.
                if (version < Authority.Map.Load(SharedMemoryLayout.CommittedVersion)) return false;
                SharedMemoryReaderTable.PublishStage("opt-out-repair-begin");
                SetVersion(version);
                SharedMemoryReaderTable.PublishStage("opt-out-repair-version");
                Authority.Map.Store(SharedMemoryLayout.ReuseEpoch,
                    checked(Authority.Map.Load(SharedMemoryLayout.ReuseEpoch) + 1));
                SharedMemoryReaderTable.PublishStage("opt-out-repair-reuse");
                _optedOut = false;
                ClearRecoveryOwner();
                Authority.Map.Store(SharedMemoryLayout.FastAdmissionDisabled, 0);
                SharedMemoryReaderTable.PublishStage("opt-out-repair-admission");
                EndFence();
                SharedMemoryReaderTable.PublishStage("opt-out-repair-end");
                LiteDB.Utils.Reachability.Sometimes("maintenance:shared-opt-out-fence-repaired");
                return true;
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
            using (UninterruptedLock.Enter(_writerGate))
            {
                while (_writerDepth != 0 && !ReferenceEquals(_writerThread, Thread.CurrentThread))
                    UninterruptedLock.WaitOn(_writerGate);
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
            using (UninterruptedLock.Enter(_writerGate))
            {
                if (_writerDepth == 0) return;
                if (!ReferenceEquals(_writerThread, Thread.CurrentThread) && _writerDepth > 1)
                    throw new InvalidOperationException("Shared mapped writer tenure ended on a different thread.");
                if (--_writerDepth != 0) return;

                try
                {
                    if (publish && !Fenced && !_openFence && _structuralDepth == 0)
                    {
                        SharedMemoryReaderTable.RequireHeader(Authority, _borrowedWrite);
                        ClearRecoveryOwner();
                        Authority.Map.Store(SharedMemoryLayout.WriterOwner, 0);
                        EndFence();
                        SharedMemoryReaderTable.PublishStage("writer-end");
                    }
                    else if (unopened && _restorable && _openFence && !Fenced && _structuralDepth == 0)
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
            using (UninterruptedLock.Enter(_writerGate))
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
            using (UninterruptedLock.Enter(_writerGate))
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
                _optedOut = false;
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
            using (UninterruptedLock.Enter(_writerGate)) { EnsureWriter(); SetVersion(version); }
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
            using (UninterruptedLock.Enter(_writerGate))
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
            using (UninterruptedLock.Enter(_writerGate))
            {
                EnsureWriter();
                if (_structuralDepth <= 0) throw new InvalidOperationException("Unbalanced Shared mapped structural publication.");
                if (--_structuralDepth != 0) return;
                if (version >= 0 && !Fenced && !_openFence) SetVersion(version);
                var epoch = Authority.Map.Load(SharedMemoryLayout.StructuralEpoch);
                if ((epoch & 1) != 0) Authority.Map.Store(SharedMemoryLayout.StructuralEpoch, checked(epoch + 1));
                if (!_openFence && !Fenced)
                {
                    ClearRecoveryOwner();
                    EndFence();
                }
                SharedMemoryReaderTable.PublishStage("structural-end");
            }
        }

        public void SlotReused()
        {
            using (UninterruptedLock.Enter(_writerGate))
            {
                EnsureWriter();
                if (Fenced) return;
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
            using (UninterruptedLock.Enter(_writerGate))
            {
                EnsureWriter();
                if (Fenced) return;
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
