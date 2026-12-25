using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        /// <summary>
        /// Called before an open-time step changes a stream (recovery, repair, trimming,
        /// conversion). Storage that cannot be written is then opened read-only instead.
        /// </summary>
        private void RequireWritableStorage()
        {
            if (_readOnlyStorage) throw new ReadOnlyOpenRequiredException();
        }

        /// <summary>
        /// Remove incomplete trailing pages only after the data header was validated.
        /// </summary>
        internal void TrimTrailingPages()
        {
            if (_readOnly) return;
            if (_dataTrailingLength != 0 || (!ChecksumsEnabled && _logTrailingLength != 0)) this.RequireWritableStorage();

            this.TrimTrailingPage(_dataPool, _dataLength + PAGE_SIZE, ref _dataTrailingLength);
            if (!ChecksumsEnabled) this.TrimTrailingPage(_logPool, _logLength + PAGE_SIZE, ref _logTrailingLength);
        }

        /// <summary>Whether the data file ends before this page or holds only zeros there.</summary>
        internal bool IsBlankDataPage(uint pageID)
        {
            var stream = _dataPool.Rent();
            try
            {
                var position = BasePage.GetPagePosition(pageID);
                if (stream.Length < position + PAGE_SIZE) return true;

                var page = new byte[PAGE_SIZE];
                stream.Position = position;

                return stream.ReadFully(page, 0, PAGE_SIZE) != PAGE_SIZE || new BufferSlice(page, 0, PAGE_SIZE).All(0);
            }
            finally
            {
                _dataPool.Return(stream);
            }
        }

        private void TrimTrailingPage(StreamPool pool, long length, ref long trailingLength)
        {
            if (trailingLength == 0) return;

            using var structural = new StructuralScope(_signals);
            var stream = pool.Writer.Value;
            this.CrashPoint("startup-before-tail-trim");
            stream.SetLength(length);
            stream.FlushToDisk();
            this.CrashPoint("startup-after-tail-trim");
            trailingLength = 0;
        }
    }
}
