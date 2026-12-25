using System;
using System.Threading;
using LiteDB.Engine;

namespace LiteDB
{
    public partial class SharedEngine
    {
        // The last read that failed on damage. It ran on a read-only snapshot, which cannot mark the file.
        private Tuple<string, Query> _damagedRead;

        private void ReportSnapshotDamage(LiteEngine snapshot, string collection, Query query)
        {
            if (!_settings.ReadOnly) snapshot.DamageFound = () => Volatile.Write(ref _damagedRead, Tuple.Create(collection, query));
        }

        /// <summary>
        /// Repeat a read that failed on damage with a writable engine, which marks the file when it fails too. The caller
        /// holds the mutex, and got the error already.
        /// </summary>
        private void ConfirmDamage()
        {
            var read = Interlocked.Exchange(ref _damagedRead, null);

            // Never call the transformation of the user twice for the same document
            if (read == null || _settings.ReadTransform != null) return;

            try
            {
                using (var engine = this.CreateEngine(false))
                using (var reader = engine.Query(read.Item1, read.Item2))
                {
                    while (reader.Read()) { }
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // The engine closed itself, and marked the file if this is damage
            }
        }

        private void ConfirmDamageOnDispose()
        {
            if (Volatile.Read(ref _damagedRead) == null || !this.TryEnterForCleanup(out var abandoned)) return;

            try
            {
                if (abandoned || _engine != null || _transactionRunning) return;

                RebuildRecovery.EnsureAvailable(_settings);
                using (this.OwnershipFrame(this.CallRetains)) this.ConfirmDamage();
            }
            catch (LiteException)
            {
                // An incomplete rebuild: the next open reports it
            }
            finally
            {
                _owner.Exit();
            }
        }
    }
}
