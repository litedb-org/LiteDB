using System;
using System.Collections.Generic;
using System.Threading;
using LiteDB.Engine;

namespace LiteDB
{
    public partial class SharedEngine
    {
        // Reads that can have failed on damage. They ran on a read-only snapshot, which cannot mark the file.
        private List<DamagedRead> _damagedReads;

        private sealed class DamagedRead
        {
            internal DamagedRead(string collection, Query query)
            {
                this.Collection = collection;
                // The caller can go on building this query, also into a write
                this.Query = query?.Copy();
            }

            internal string Collection { get; }

            internal Query Query { get; }
        }

        private void ReportSnapshotDamage(LiteEngine snapshot, string collection, Query query)
        {
            if (_settings.ReadOnly) return;

            var read = new DamagedRead(collection, query);

            snapshot.DamageFound = () => this.AddDamagedReads(new[] { read });
        }

        private void AddDamagedReads(IEnumerable<DamagedRead> reads)
        {
            List<DamagedRead> before, after;

            do
            {
                before = Volatile.Read(ref _damagedReads);
                after = new List<DamagedRead>(reads);
                if (before != null) after.AddRange(before);
            }
            while (Interlocked.CompareExchange(ref _damagedReads, after, before) != before);
        }

        /// <summary>
        /// Repeat the reads that failed on damage with a writable engine, which marks the file when one of them fails too.
        /// The caller holds the mutex, and got the error already.
        /// </summary>
        private void ConfirmDamage()
        {
            var reads = Interlocked.Exchange(ref _damagedReads, null);

            if (reads == null) return;

            var settings = _settings.Clone();
            settings.ReadTransform = null; // a callback of the user, which never finds damage

            try
            {
                using (var engine = this.CreateEngine(false, settings))
                {
                    foreach (var read in reads)
                    {
                        using (var reader = engine.Query(read.Collection, read.Query))
                        {
                            while (reader.Read()) { }
                        }
                    }
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // The engine closed itself, and marked the file if this is damage
            }
        }

        private void ConfirmDamageOnDispose()
        {
            if (Volatile.Read(ref _damagedReads) == null || !this.TryEnterForCleanup(out var abandoned)) return;

            try
            {
                if (abandoned || _engine != null || _transactionRunning) return;

                RebuildRecovery.EnsureAvailable(_settings);
#if NET8_0_OR_GREATER
                this.EnsureCoordination(allowCreate: false, writing: true);
#else
                LiteDB.Client.Shared.SharedCoordinationFallback.RevokeIfPresent(_settings.Filename);
#endif
                using (this.OwnershipFrame(this.CallRetains)) this.ConfirmDamage();
            }
            catch (Exception ex) when (ex is LiteException || ex is System.IO.IOException || ex is UnauthorizedAccessException)
            {
                // Dispose must not fail because of this: the next open that reads the damage reports it again
            }
            finally
            {
                _owner.Exit();
            }
        }
    }
}
