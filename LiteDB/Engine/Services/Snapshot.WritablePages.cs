using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        /// <summary>
        /// Get all snapshot pages (can or not include collectionPage) - If included, will be last page.
        /// foreach over the result allocates nothing.
        /// </summary>
        public WritablePages GetWritablePages(bool dirty, bool includeCollectionPage)
        {
            return new WritablePages(this, dirty, includeCollectionPage);
        }

        internal readonly struct WritablePages : IEnumerable<BasePage>
        {
            private readonly Snapshot _snapshot;
            private readonly bool _dirty;
            private readonly bool _includeCollectionPage;

            internal WritablePages(Snapshot snapshot, bool dirty, bool includeCollectionPage)
            {
                _snapshot = snapshot;
                _dirty = dirty;
                _includeCollectionPage = includeCollectionPage;
            }

            public WritablePageEnumerator GetEnumerator() => new WritablePageEnumerator(_snapshot, _dirty, _includeCollectionPage);

            IEnumerator<BasePage> IEnumerable<BasePage>.GetEnumerator() => this.GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this.GetEnumerator();
        }

        /// <summary>
        /// Reads the state of the snapshot and of each page only when it moves, as an iterator method does:
        /// a caller can take the buffer of the current page before it moves on.
        /// </summary>
        internal struct WritablePageEnumerator : IEnumerator<BasePage>
        {
            private enum Step : byte { Start, LocalPages, Done }

            private readonly Snapshot _snapshot;
            private readonly bool _dirty;
            private readonly bool _includeCollectionPage;
            private PageTable<BasePage>.ValueEnumerator _pages;
            private Step _step;

            internal WritablePageEnumerator(Snapshot snapshot, bool dirty, bool includeCollectionPage)
            {
                _snapshot = snapshot;
                _dirty = dirty;
                _includeCollectionPage = includeCollectionPage;
                _pages = default;
                _step = Step.Start;
                this.Current = null;
            }

            public BasePage Current { get; private set; }

            public bool MoveNext()
            {
                if (_step == Step.Start)
                {
                    ENSURE(!_snapshot._disposed, "the snapshot is disposed");

                    // if snapshot is read only, just exit
                    if (_snapshot._mode == LockMode.Read)
                    {
                        _step = Step.Done;
                        return false;
                    }

                    _pages = _snapshot._localPages.Values.GetEnumerator();
                    _step = Step.LocalPages;
                }

                if (_step == Step.LocalPages)
                {
                    while (_pages.MoveNext())
                    {
                        var page = _pages.Current;
                        if (!page.OwnsBuffer || page.IsDirty != _dirty) continue;

                        ENSURE(page.PageType != PageType.Header && page.PageType != PageType.Collection, "local cache cann't contains this page type");

                        this.Current = page;
                        return true;
                    }

                    _step = Step.Done;
                    var collectionPage = _snapshot._collectionPage;
                    if (_includeCollectionPage && collectionPage != null && collectionPage.OwnsBuffer && collectionPage.IsDirty == _dirty)
                    {
                        this.Current = collectionPage;
                        return true;
                    }
                }

                return false;
            }

            object System.Collections.IEnumerator.Current => this.Current;
            void System.Collections.IEnumerator.Reset() => throw new System.NotSupportedException();
            public void Dispose() { }
        }
    }
}
