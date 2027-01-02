using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        // A caller log stream other than a MemoryStream may hold frames after their write returned
        // (a BufferedStream) and write them during a later write, seek, length query or flush, where it
        // can tear one; a reader's access hands such a failure to the writer (HeldWrites). LiteDB's
        // own files never hold a frame back: their buffer is smaller than one.
        private readonly bool _logMayBuffer;

        /// <summary>
        /// Write all pages inside log file in a thread safe operation.
        /// Takes ownership of each yielded frame, including on failure.
        /// </summary>
        public int WriteLogDisk(IEnumerable<PageBuffer> pages, Action<uint, long> written = null,
            IReadOnlyDictionary<uint, PagePosition> transactionPages = null)
        {
            return this.WriteLogDisk(pages, written, transactionPages, null, null);
        }

        internal int WriteLogDisk(IEnumerable<PageBuffer> pages, Action<uint, long> written,
            TransactionPages transactionPages, Func<uint> nextTransactionID)
        {
            return this.WriteLogDisk(pages, written, transactionPages.DirtyPages,
                transactionPages, nextTransactionID);
        }

        private int WriteLogDisk(IEnumerable<PageBuffer> pages, Action<uint, long> written,
            IReadOnlyDictionary<uint, PagePosition> transactionPages,
            TransactionPages transactionState, Func<uint> nextTransactionID)
        {
            var count = 0;
            var hasConfirmation = false;
            var reusePublished = false;
            Exception removedAppendFailure = null;
            (_signals as IWriteAdmissionSignals)?.ValidateWrite();
            var stream = this.WalWriter;
            var group = CommitGroup;
            long commitTicket = 0;
            Exception flushFailure = null;
            var ownsFailure = false;

            // do a global write lock - only 1 thread can write on disk at time
            using (UninterruptedLock.Enter(stream))
            {
                _state.Validate();
                this.RequireOwnEmptyLog(stream);
                // Track plain-file extents for internal cache-only transactions.
                // Wrappers and arbitrary producers keep their per-frame I/O probes.
                // The first query stays inside WriteLogPage's uncertain preparation;
                // every batch re-reads after padding, checkpoint or header journaling.
                var trackLength = !_durableCommits && transactionState != null && !_logMayBuffer && ChecksumsEnabled &&
                    stream is ChecksummedWalStream wal && wal.RawStream.IsPlainFile();
                long? batchLength = null;
                var previousVersion = checked((int)(_checksums.LastConfirmedPosition / PAGE_SIZE + 1));
                var uncertain = false;
                try
                {
                    // A power loss must not keep these frames without the header of their database.
                    if (_dataHeaderUnproven)
                    {
                        try { this.SyncCreatedHeader(); }
                        catch (Exception ex)
                        {
                            this.RecordWriteFailure("A device sync", ex);
                            uncertain = true;
                            throw;
                        }
                    }
                    using (var iterator = pages.GetEnumerator())
                    {
                        if (!iterator.MoveNext()) return 0;

                        var transactionAnchored = transactionPages != null && transactionPages.Count > 0;
                        var rebase = !ChecksumsEnabled && transactionState != null &&
                            transactionState.TransactionID < _lastWalTransactionID;
                        var previousPositions = rebase
                            ? transactionPages.Values.Select(x => x.Position).Distinct().ToArray()
                            : Array.Empty<long>();

                        if (rebase)
                        {
                            do transactionState.TransactionID = nextTransactionID();
                            while (transactionState.TransactionID <= _lastWalTransactionID);

                            // The first new-ID frame must append before old frames are
                            // rewritten, otherwise a crash could leave the high ID only
                            // in an earlier slot that legacy recovery does not observe.
                            transactionAnchored = false;
                        }

                        PageBuffer delayedConfirmation = null;
                        var first = true;

                        try
                        {
                            do
                            {
                                var page = iterator.Current;
                                if (transactionState != null)
                                {
                                    page.Write(transactionState.TransactionID, BasePage.P_TRANSACTION_ID);
                                }

                                if (first && rebase && page.ReadBool(BasePage.P_IS_CONFIRMED))
                                {
                                    delayedConfirmation = _cache.NewPage();
                                    Buffer.BlockCopy(page.Array, page.Offset, delayedConfirmation.Array,
                                        delayedConfirmation.Offset, PAGE_SIZE);
                                    page.Write(false, BasePage.P_IS_CONFIRMED);
                                }

                                this.WriteLogPage(stream, page, written, transactionPages,
                                    ref transactionAnchored, first && rebase,
                                    ref count, ref hasConfirmation, ref reusePublished, ref uncertain,
                                    ref removedAppendFailure, trackLength, ref batchLength);

                                if (first && rebase)
                                {
                                    // Old frames may already be durable from a safepoint.
                                    // Make their new-ID tail anchor equally durable first.
                                    uncertain = true;
                                    this.CrashPoint("wal-rebase-before-anchor-flush");
                                    this.FlushLogToDisk(stream);
                                    // RewriteLogTransactionIDs overwrites earlier WAL slots in place.
                                    // Keep the batch uncertain until every overwrite has returned so a
                                    // torn legacy transaction ID stops the engine before rollback appends.
                                    this.CrashPoint("wal-rebase-before-rewrite");
                                    this.RewriteLogTransactionIDs(stream, previousPositions,
                                        transactionState.TransactionID, ref reusePublished);
                                    if (!_logMayBuffer) uncertain = false;
                                }

                                first = false;
                            }
                            while (iterator.MoveNext());

                            if (delayedConfirmation != null)
                            {
                                this.WriteLogPage(stream, delayedConfirmation, written,
                                    transactionPages, ref transactionAnchored, false, ref count,
                                    ref hasConfirmation, ref reusePublished, ref uncertain,
                                    ref removedAppendFailure, trackLength, ref batchLength);
                                delayedConfirmation = null;
                            }
                        }
                        finally
                        {
                            if (delayedConfirmation?.State == FrameState.Writable)
                            {
                                _cache.DiscardPage(delayedConfirmation);
                            }
                        }
                    }
                }
                catch (Exception ex) when (uncertain || hasConfirmation ||
                    (ex is IOException && !ReferenceEquals(ex, removedAppendFailure)))
                {
                    // I/O errors between writes are terminal, but successful append cleanup can
                    // establish consistency. Exempt only that exact failure: iterator disposal
                    // can throw another I/O error while unwinding the safely removed append.
                    // A confirmation can already be durable even if publication/iteration failed.
                    // A failed write can leave a torn frame: in the middle of the WAL (an overwrite of
                    // an existing slot), at its end when the truncation that removes a failed append
                    // failed too or had to keep a header journal, or anywhere in this batch when the
                    // stream buffers frames it already accepted. Recovery stops at the first invalid
                    // frame. Whatever the exception type, stop before releasing the writer: no later
                    // commit may be appended (and acknowledged) behind it.
                    flushFailure = ex as IOException ?? new IOException("WAL frame write failed.", ex);
                    ownsFailure = _state.BeginStop(flushFailure);
                }

                // Grouped writers publish pending versions, but readers and acknowledgements
                // wait for a barrier covering every preceding frame. Preserve the torn-write
                // stop above: a failed batch must never issue a ticket or enter a barrier.
                if (flushFailure == null && hasConfirmation && group != null)
                {
                    commitTicket = group.Append(previousVersion,
                        checked((int)(_checksums.LastConfirmedPosition / PAGE_SIZE + 1)));
                    if (transactionState != null) transactionState.CommitTicket = commitTicket;
                }
                else if (flushFailure == null && hasConfirmation)
                {
                    try
                    {
                        this.CrashPoint("wal-before-durable-flush");
                        this.FlushConfirmedLog(stream, transactionState);
                        this.CrashPoint("wal-after-durable-flush");
                        // After unsupported device sync stopped new grouped appends, an earlier
                        // ticket can still be pending and keep readers capped below this commit's
                        // version. Join that prefix: the caller's ticket completion then retires it
                        // and lifts the cap before this commit is acknowledged.
                        if (transactionState != null)
                        {
                            var pending = Volatile.Read(ref _commitGroup)?.PendingTicket ?? 0;
                            if (pending > transactionState.CommitTicket) transactionState.CommitTicket = pending;
                        }
                    }
                    catch (Exception ex)
                    {
                        // The confirmation may already be durable. Stop the engine;
                        // rollback or further writes cannot resolve this uncertainty.
                        // Publish the failure before releasing the writer lock, but
                        // defer teardown: cleanup can need the WAL-index lock while a
                        // partial checkpoint owns it and waits for this monitor.
                        flushFailure = ex as IOException ?? new IOException("WAL durable flush failed.", ex);
                        ownsFailure = _state.BeginStop(flushFailure);
                    }
                }
                else if (flushFailure == null)
                {
                    try
                    {
                        this.CrashPoint("wal-before-batch-flush");
                        stream.Flush();
                    }
                    catch (Exception ex)
                    {
                        // Flush includes checksum padding/truncation, even for non-buffering files.
                        // A failure leaves durability uncertain; stop under the writer lock.
                        flushFailure = ex as IOException ?? new IOException("WAL write flush failed.", ex);
                        ownsFailure = _state.BeginStop(flushFailure);
                    }
                }
            }

            if (flushFailure != null)
            {
#if DEBUG || TESTING
                try
                {
                    Reachability.FaultPoint("AfterFailedWalWrite");
                    _state.AfterFailedWalWrite?.Invoke();
                }
                catch (Exception hookFailure)
                {
                    // Test observers/hooks are diagnostic only. They must never replace the
                    // storage failure or skip the stop completion that releases transactions.
                    LOG($"after-failed-WAL-write hook failed: {hookFailure.Message}", "ERROR");
                }
#endif
                _state.CompleteStop(flushFailure, ownsFailure);

                // Another thread stopped the engine and closed the log under this write. Nothing is acknowledged, and only
                // a confirmed batch can be durable: its caller must hear about that.
                if (!ownsFailure && !hasConfirmation) _state.ThrowIfStopped();

                throw flushFailure;
            }

            if (commitTicket != 0 && !(transactionState?.DeferCommitSync ?? false))
            {
                try { group.EnsureDurable(commitTicket); }
                // A Dispose closed the engine before this commit's sync. The log holds the whole transaction, so the
                // index must get it before the close's checkpoint compares the two. Like a grouped commit, it
                // ends with this error when it completes its ticket.
                catch (LiteException ex) when (ex.ErrorCode == LiteException.ENGINE_DISPOSED &&
                    transactionState != null && _state.ClosedByDispose) { }
            }

            return count;
        }

        private void WriteLogPage(Stream stream, PageBuffer page, Action<uint, long> written,
            IReadOnlyDictionary<uint, PagePosition> transactionPages, ref bool transactionAnchored,
            bool forceAppend, ref int count, ref bool hasConfirmation, ref bool reusePublished,
            ref bool uncertain, ref Exception removedAppendFailure, bool trackLength, ref long? batchLength)
        {
            var previousLogLength = _logLength;
            long? previousStreamLength = null;
            var overwrite = false;
            var prepared = false;
            // A buffering stream may still hold (and tear) a frame this batch wrote before this one.
            var earlierHeld = uncertain;
            PageBuffer readable = null;

            try
            {
                ENSURE(page.ShareCounter == BUFFER_WRITABLE, "to enqueue page, page must be writable");
                // Length, allocation's sync probe and seek can themselves perform I/O.
                // Keep any failure terminal until all preparation has returned, even if a
                // caller stream reports it with a non-I/O exception.
                uncertain = true;
                previousStreamLength = batchLength ?? stream.Length;
                var pageID = page.ReadUInt32(BasePage.P_PAGE_ID);
                var isConfirmed = page.ReadBool(BasePage.P_IS_CONFIRMED);

                // Only this transaction can see its unconfirmed slots. Keep the
                // confirmation page last so recovery sees every page. A snapshot of
                // this transaction (e.g. $dump) can still hold the old version:
                // append then, and the old frame stays part of the transaction.
                if (!forceAppend && !isConfirmed && transactionPages != null &&
                    transactionPages.TryGetValue(pageID, out var previous) && _checksums.CanReuse(previous.Position) &&
                    _cache.TryInvalidate(previous.Position, FileOrigin.Log))
                {
                    page.Position = previous.Position;
                }
                else
                {
                    // Recovery selects a transaction's last physical occurrence
                    // of a page. A checkpoint may add earlier free slots between
                    // safepoints, but a rewritten page must stay after its own
                    // earlier occurrence (other transactions may reuse freely).
                    var minimum = transactionPages != null && transactionPages.TryGetValue(pageID, out var prior)
                        ? prior.Position + PAGE_SIZE : 0;
                    page.Position = this.AllocateLogPosition(pageID, isConfirmed, transactionAnchored, minimum);
                }
                // Invalidate before the first destructive write in this locked batch.
                // Cached snapshots cannot be installed while Shared ownership is held.
                if (page.Position < previousStreamLength.Value) this.PublishWalReuse(ref reusePublished);
                this.RecordLogPosition(pageID, page.Position);
                this.SlotWritten(page.Position);
                this.RecordLogTransactionID(page.ReadUInt32(BasePage.P_TRANSACTION_ID));
                page.Origin = FileOrigin.Log;
                stream.Position = page.Position;
                prepared = true;
                uncertain = earlierHeld;

#if DEBUG || TESTING
                Reachability.FaultPoint("SimulateDiskWriteFail");
                _state.SimulateDiskWriteFail?.Invoke(page);
#endif

                this.CrashPoint(isConfirmed ? "wal-confirmation-before-write" : "wal-page-before-write");
                (_signals as IWriteAdmissionSignals)?.ValidateWrite();
                this.PreserveFileVersion(page);
                // From here a failure can leave part of the frame on the stream. A buffering stream
                // can still tear it after the write returned, until the batch's final flush.
                overwrite = page.Position < previousStreamLength.Value;
                uncertain = true;
                var checksummed = stream as ChecksummedWalStream;
                var coalesce = isConfirmed && !overwrite && !_logMayBuffer &&
                    checksummed != null && checksummed.RawStream.IsPlainFile();
                if (coalesce)
                {
                    checksummed.WriteFinalPadded(page.Array, page.Offset);
                }
                else
                {
                    stream.Write(page.Array, page.Offset, PAGE_SIZE);
                }
                if (trackLength) batchLength = Math.Max(previousStreamLength.Value, page.Position + PAGE_SIZE);
                if (!_logMayBuffer) uncertain = isConfirmed;
                hasConfirmation |= isConfirmed;
                this.CrashPoint(isConfirmed ? "wal-confirmation-after-write" : "wal-page-after-write");

                // Publish only after the bytes are written to the stream.
                // The callback can make the position visible to readers.
                readable = _cache.MoveToReadable(page);
                written?.Invoke(pageID, readable.Position);

                transactionAnchored = true;
                count++;
            }
            catch (Exception failure)
            {
                // The producer transferred ownership before yielding.
                // Recycle failed frames and undo unpublished reservations.
                if (readable == null && page.State == FrameState.Writable)
                {
                    _cache.DiscardPage(page);
                    Interlocked.Exchange(ref _logLength, previousLogLength);
                    // The stream length excludes an outstanding header journal: never truncate it away.
                    if (previousStreamLength.HasValue && _checksums.JournalBytes == 0)
                    {
                        try
                        {
                            this.PublishWalReuse(ref reusePublished);
                            this.CrashPoint("wal-before-failed-append-truncate");
                            stream.SetLength(previousStreamLength.Value);
                            _logFactory.TrimCapacity(stream);
                            this.CrashPoint("wal-after-failed-append-truncate");
                            // The truncation removes a torn append, not a torn overwrite of an earlier slot
                            // nor an earlier frame of this batch that a buffering stream still held.
                            if (prepared && !overwrite && !earlierHeld)
                            {
                                uncertain = false;
                                removedAppendFailure = failure;
                            }
                        }
                        catch (Exception cleanup)
                        {
                            // The torn frame stays, or its removal may not be durable: report the write
                            // failure that left it, not its cleanup.
                            LOG($"removing a failed WAL write failed too: {cleanup.Message}", "ERROR");
                            ExceptionDispatchInfo.Capture(failure).Throw();
                        }
                    }
                }

                throw;
            }
            finally
            {
                readable?.Release();
            }
        }
    }
}
