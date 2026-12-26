using System;

namespace LiteDB.Engine
{
    internal partial class BufferReader
    {
        private bool _sourceFailed;

        /// <summary>
        /// Set only while reading a stored document: its undecodable bytes are then damage of the data file. Bytes that a
        /// caller hands to <see cref="BsonSerializer"/> keep their own errors.
        /// </summary>
        internal PageAddress? DocumentAddress { get; set; }

        /// <summary>
        /// Move to the next segment. Loading it can run code of the caller's stream, so its failure is never damage.
        /// </summary>
        private bool TryNextSegment()
        {
            try
            {
                if (_source != null)
                {
                    if (!_source.MoveNext()) return false;

                    _current = _source.Current;
                    return true;
                }

                // Keep the last segment at the end: callers still compare their position with it.
                if (_dataSource == null || !_dataSource.TryRead(ref _nextAddress, ref _dataBlockCount, out var next)) return false;

                _current = next;
                return true;
            }
            catch
            {
                _sourceFailed = true;
                throw;
            }
        }

        internal bool IsDocumentDamage(Exception ex) =>
            this.DocumentAddress.HasValue && !_sourceFailed && StorageDamage.IsDecodeFailure(ex);

        internal LiteException ReportDocument(Exception ex) =>
            StorageDamage.Report(ex, $"document at {this.DocumentAddress} (byte {_position})");

        private Exception Classify(Exception ex) => this.IsDocumentDamage(ex) ? this.ReportDocument(ex) : ex;
    }
}
