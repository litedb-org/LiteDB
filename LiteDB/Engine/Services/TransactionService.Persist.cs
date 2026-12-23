using System;
using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class TransactionService
    {
        /// <summary>
        /// Persist all dirty in-memory pages (in all snapshots) and clear local pages list (even clean pages)
        /// </summary>
        private int PersistDirtyPages(bool commit)
        {
            // Reuse this transaction's unconfirmed slots across safepoints.
            // Disk always appends the confirmation page, preserving recovery order.
            int count;
            try
            {
                count = _disk.WriteLogDisk(this.TakeDirtyPages(commit), this.PageWritten, _transPages, _walIndex.TransactionIDSource);
            }
            // A failed batch (a safepoint's or a commit's) names the log file, which its record reports.
            catch (Exception ex) when (_disk.NameLogWriteFailure(ex)) { throw; }

            if (_transPages.HeaderChanged)
            {
                _header.TransactionID = this.TransactionID;
            }

            // now, discard all clean pages (because those pages are writable and must be readable)
            // from write snapshots
            var clean = new WritablePageCursor(_snapshots, false, commit);
            while (clean.MoveNext(out var page))
            {
                _disk.DiscardCleanPage(page.TakeBuffer());
            }

            return count;
        }

        // Records where the disk wrote a page of this transaction.
        private void PageWritten(uint pageID, long position)
        {
            if (pageID == 0) _headerPosition = position;
            else _transPages.DirtyPages[pageID] = new PagePosition(pageID, position);
        }

        /// <summary>
        /// Hands over the buffer of each dirty page in log order. This stays an iterator: the disk writes a
        /// page before the next one is prepared, so a failed write leaves the buffers of the pages after it
        /// with their snapshots.
        /// </summary>
        private IEnumerable<PageBuffer> TakeDirtyPages(bool commit)
        {
            var dirty = 0;
            var deletedTailLinked = false;

            // get all dirty pages from all write snapshots
            // can include (or not) collection pages
            // update DirtyPagesLog inside transPage for all dirty pages was write on disk
            var pages = new WritablePageCursor(_snapshots, true, commit);

            // mark last dirty page as confirmed only if there is no header change in commit
            var markLastAsConfirmed = commit && _transPages.HeaderChanged == false;

            // look one page ahead to know which one is the last
            var hasPage = pages.MoveNext(out var page);
            while (hasPage)
            {
                hasPage = pages.MoveNext(out var next);

                // update page transactionID
                page.TransactionID = this.TransactionID;

                // if last page, mask as confirm (only if a real commit and no header changes)
                if (!hasPage)
                {
                    page.IsConfirmed = markLastAsConfirmed;
                }

                // if current page is last deleted page, point this page to last free
                if (_transPages.LastDeletedPageID == page.PageID && commit)
                {
                    ENSURE(_transPages.HeaderChanged, "must header be in lock");
                    ENSURE(page.PageType == PageType.Empty, "must be marked as deleted page");

                    // join existing free list pages into new list of deleted pages
                    page.NextPageID = _header.FreeEmptyPageList;

                    // and now, set header free list page to this new list
                    _header.FreeEmptyPageList = _transPages.FirstDeletedPageID;
                    deletedTailLinked = true;
                }

                page.UpdateBuffer();

                // Disk owns each yielded buffer, including failed writes.
                // Cleanup must skip it even if the frame has been recycled.
                yield return page.TakeBuffer();

                dirty++;
                page = next;
            }

            // A safepoint can persist and evict every deleted page before
            // Commit. Re-emit the tail so it links the new deleted-page
            // chain to the previous header free list before publishing the
            // header that points at the chain's head.
            if (commit && _transPages.DeletedPages > 0 && !deletedTailLinked)
            {
                ENSURE(_transPages.DirtyPages.TryGetValue(_transPages.LastDeletedPageID, out var position),
                    "deleted tail must have a persisted WAL position");
                var buffer = _reader.ReadPage(position.Position, true, FileOrigin.Log);
                var tail = BasePage.ReadPage<BasePage>(buffer);
                ENSURE(tail.PageType == PageType.Empty, "deleted tail must be an empty page");
                tail.NextPageID = _header.FreeEmptyPageList;
                tail.TransactionID = this.TransactionID;
                tail.IsConfirmed = false;
                _header.FreeEmptyPageList = _transPages.FirstDeletedPageID;
                tail.UpdateBuffer();
                yield return tail.TakeBuffer();
                dirty++;
            }

            // A final safepoint can leave every changed page on disk. Append
            // a confirmed copy so this commit still publishes those slots.
            if (markLastAsConfirmed && dirty == 0 && _transPages.DirtyPages.Count > 0)
            {
                var written = _transPages.DirtyPages.Values.GetEnumerator();
                written.MoveNext();
                var buffer = _reader.ReadPage(written.Current.Position, true, FileOrigin.Log);
                buffer.Write(true, BasePage.P_IS_CONFIRMED);
                yield return buffer;
            }

            // in commit with header page change, last page will be header
            if (commit && _transPages.HeaderChanged)
            {
                // update this confirm page with current transactionID
                _header.TransactionID = this.TransactionID;

                // this header page will be marked as confirmed page in log file
                _header.IsConfirmed = true;

                // invoke all header callbacks (new/drop collections)
                _transPages.OnCommit(_header);

                foreach (var headerPage in _header.Allocations.CommitHeader(_header, _transPages, this.TransactionID, _disk))
                {
                    yield return headerPage;
                }
            }
        }

        /// <summary>
        /// The dirty or the clean pages of every write snapshot, in the order of the snapshots.
        /// </summary>
        private struct WritablePageCursor
        {
            private readonly TransactionSnapshots _snapshots;
            private readonly bool _dirty;
            private readonly bool _includeCollectionPages;
            private int _next;
            private bool _inSnapshot;
            private Snapshot.WritablePageEnumerator _pages;

            internal WritablePageCursor(TransactionSnapshots snapshots, bool dirty, bool includeCollectionPages)
            {
                _snapshots = snapshots;
                _dirty = dirty;
                _includeCollectionPages = includeCollectionPages;
                _next = 0;
                _inSnapshot = false;
                _pages = default;
            }

            internal bool MoveNext(out BasePage page)
            {
                while (true)
                {
                    if (!_inSnapshot)
                    {
                        var snapshot = _snapshots.NextWritable(ref _next);
                        if (snapshot == null)
                        {
                            page = null;
                            return false;
                        }
                        _pages = snapshot.GetWritablePages(_dirty, _includeCollectionPages).GetEnumerator();
                        _inSnapshot = true;
                    }

                    if (_pages.MoveNext())
                    {
                        page = _pages.Current;
                        return true;
                    }
                    _inSnapshot = false;
                }
            }
        }
    }
}
