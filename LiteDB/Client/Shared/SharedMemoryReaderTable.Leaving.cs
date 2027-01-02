#if NET8_0_OR_GREATER
using System;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // Shared linger: which of the participant's writable connections is the last to leave, and the
    // process's published intention to leave.
    internal sealed partial class SharedMemoryReaderTable
    {
        // Writable facades whose connection's Dispose began and has not detached them yet.
        private int _leavingFacades;

        /// <summary>
        /// A writable connection is being disposed: true when every writable connection of the participant is, so
        /// this one is the last (review r-linger-onp5-round2 G1: read-only connections of this process may remain,
        /// and they never write). Marked and counted in one step: of several that are disposed at the same time
        /// exactly one, the last to mark itself, runs the idle step.
        /// </summary>
        internal bool LastWritableToLeave(SharedMemoryReaders facade)
        {
            using (UninterruptedLock.Enter(_gate))
            {
                if (!facade.Leaving) _leavingFacades++;
                facade.Leaving = true;
                return _leavingFacades == _writableFacades;
            }
        }

        // This process's last writable connection is leaving (SharedMemoryLayout.Leaving).
        private volatile bool _leaving;

        /// <summary>The last writable connection starts its idle step: from now on this process is not in use.</summary>
        internal void PublishLeaving()
        {
            try
            {
                if (Authority.Slot < 0) return;
                _leaving = true;
                Authority.Map.Store(Authority.Block + SharedMemoryLayout.Leaving, 1);
            }
            catch (Exception) { /* A hint only: without it the process counts as in use. */ }
        }

        /// <summary>Another connection of this process attached: it may write, so the process is in use again.</summary>
        internal void WithdrawLeaving()
        {
            if (!_leaving) return;
            _leaving = false;
            try { Authority.Map.Store(Authority.Block + SharedMemoryLayout.Leaving, 0); }
            catch (Exception) { /* The next claim zeroes the block. */ }
        }
    }
}
#endif
