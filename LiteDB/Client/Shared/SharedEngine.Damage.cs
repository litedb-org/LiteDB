using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        // Reads that can have failed on damage. They ran on a read-only snapshot, which cannot mark the file.
        private DamagedRead[] _damagedReads;

        private bool HasDamagedReads => Volatile.Read(ref _damagedReads) != null;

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

        /// <summary>Query a read-only snapshot, and remember the query when it fails on damage, now or while it is read.</summary>
        private IBsonDataReader ReadSnapshot(LiteEngine snapshot, string collection, Query query)
        {
            // These can write files and data, so they must not run twice
            if (_settings.ReadOnly || collection == null ||
                collection.StartsWith("$query", StringComparison.OrdinalIgnoreCase) ||
                collection.StartsWith("$file", StringComparison.OrdinalIgnoreCase)) return snapshot.Query(collection, query);

            var read = new DamagedRead(collection, query);

            try
            {
                return new DamageReportingReader(snapshot.Query(collection, query), ex => this.AddDamagedRead(snapshot, read, ex));
            }
            catch (Exception ex) when (this.AddDamagedRead(snapshot, read, ex))
            {
                throw;
            }
        }

        // Runs as an exception filter, so the exception passes with its own stack trace. Damage has stopped the snapshot;
        // the same error from a callback of the user has not.
        private bool AddDamagedRead(LiteEngine snapshot, DamagedRead read, Exception ex)
        {
            if (!(ex is LiteException error) || error.ErrorCode != LiteException.INVALID_DATAFILE_STATE || !snapshot.IsStopped) return false;

            DamagedRead[] before, after;

            do
            {
                before = Volatile.Read(ref _damagedReads);
                if (before?.Contains(read) == true) break;
                // The first one found the damage, which can have closed the engine of the others
                after = (before ?? Array.Empty<DamagedRead>()).Concat(new[] { read }).ToArray(); // .NET Framework 4.6.2 has no Append
            }
            while (Interlocked.CompareExchange(ref _damagedReads, after, before) != before);

            return false;
        }

        /// <summary>
        /// Repeat the reads that failed on damage with a writable engine, which marks the file when one of them fails too.
        /// The caller holds the mutex, no engine is open, and the error was reported already.
        /// </summary>
        private void ConfirmDamage(bool recoveredAbandonedOwner = false, bool writing = false, bool final = false)
        {
            var reads = Interlocked.Exchange(ref _damagedReads, null);

            if (reads == null) return;

            foreach (var read in reads)
            {
                try
                {
                    var settings = this.RetainedCoreSettings();
                    settings.ReadTransform = null; // a callback of the user, which never finds damage

                    // Each with its own engine: an error of another reader can close it
                    this.OpenCore(recoveredAbandonedOwner, final, writing, settings);
                    try
                    {
                        using (var reader = _engine.Query(read.Collection, read.Query))
                        {
                            while (reader.Read()) { }
                        }
                    }
                    finally
                    {
                        var engine = _engine;
                        _engine = null;
                        this.CloseRetainedCore(engine, checkpoint: false);
                    }
                }
                catch (LiteException ex) when (ex.ErrorCode == LiteException.INVALID_DATAFILE_STATE)
                {
                    return; // The engine marked the file
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    // The caller got the error that matters
                }
            }
        }

        private void ConfirmDamageOnDispose(Stopwatch waited)
        {
            if (!this.HasDamagedReads) return;

            bool abandoned;

            // Another connection can hold the mutex for a moment
            while (!this.TryEnterForCleanup(out abandoned, out var refusal))
            {
                if (refusal != null || waited.Elapsed >= DisposeCheckpointWait ||
                    SharedTransactionOwnership.IsHeldByOther(_mutexName, this, Thread.CurrentThread)) return;
                UninterruptedLock.Finish(() => Thread.Sleep(10));
            }

            try
            {
                // A caller can have moved the damaged file away already
                if (abandoned || _engine != null || _transactionRunning || !File.Exists(_settings.Filename)) return;

                using (this.OwnershipFrame(this.CallRetains)) this.ConfirmDamage(final: true);
            }
            catch (Exception ex) when (ex is LiteException || ex is IOException || ex is UnauthorizedAccessException)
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
