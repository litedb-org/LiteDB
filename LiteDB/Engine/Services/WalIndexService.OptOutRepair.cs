using System;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    internal partial class WalIndexService
    {
        /// <summary>
        /// Q1 (owner decision 2026-12-17): repair the mapped publication fence that only this
        /// writer's opted-out commits (DurableCommits = false) set. Read the fence's serial, then the
        /// last confirmed version, then sync the WAL and its directory: every commit up to that
        /// version is durable, so it may be published as the protected opener would. A fence set
        /// for any other reason (a failure, a stop, a degraded or unverifiable flush) is never
        /// repaired here. Runs with no engine lock held; a commit that confirms meanwhile fences
        /// again, and the writer then refuses the repair. A failed sync fences for recovery and
        /// throws: the caller must not checkpoint or write after it.
        /// </summary>
        /// <returns>Whether the fence was cleared.</returns>
        internal bool RepairOptedOutPublication()
        {
            if (!(_signals is IWriteAdmissionSignals mapped) || !_disk.OptedOutFence) return false;
            var serial = mapped.OptedOutSerial;
            if (serial == 0) return false;
            int version;
            _indexLock.TryEnterReadLock(-1);
            try { version = _currentReadVersion; }
            finally { _indexLock.ExitReadLock(); }
            version = Math.Min(version, _disk.CommitReadVersionLimit);
            bool synced;
            try { synced = _disk.SyncOptedOutLog(); }
            catch
            {
                mapped.FenceUncertain();
                throw;
            }
            // Degraded or unverifiable since the commits: only the protected opener repairs it now.
            if (!synced)
            {
                mapped.FenceUncertain();
                Reachability.Sometimes("refusal:shared-opt-out-repair-declined");
                return false;
            }
            // Another opted-out commit or any other reason fenced meanwhile: it stays fenced.
            if (mapped.RepairOptedOut(serial, version)) return true;
            Reachability.Sometimes("refusal:shared-opt-out-repair-declined");
            return false;
        }
    }
}
