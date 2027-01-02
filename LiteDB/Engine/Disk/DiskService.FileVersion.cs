using System;
using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        internal byte FileVersion { get; set; } = HeaderPage.FILE_VERSION;

        /// <summary>
        /// Publish the vector format before any vector bytes can enter the WAL.
        /// </summary>
        internal void PromoteVectorFormat() => this.PromoteFileFormat(HeaderPage.VECTOR_FILE_VERSION);

        /// <summary>
        /// Writes hold the header lock and an active transaction; startup migration
        /// owns the disk exclusively. Only the persisted header is copied, never
        /// uncommitted header fields. Flush before publishing dependent WAL pages.
        /// A checkpoint (<paramref name="checkpointStops"/>) holds the WAL writer until it stopped
        /// the engine after any failure, so the promotion leaves the stop to it.
        /// </summary>
        internal void PromoteFileFormat(byte version, bool checkpointStops = false)
        {
            if (FileVersion >= version) return;
            if (!ChecksumsEnabled) throw new InvalidOperationException("Enable checksums before promoting index storage.");
            var writer = this.WalWriter;
            _signals?.StructuralBegin();
            Exception failure = null;
            try
            {
                this.WriteFileVersion(writer, version, checkpointStops);
            }
            catch (Exception error)
            {
                failure = error;
                throw;
            }
            finally
            {
                try { _signals?.StructuralEnd(-1); }
                // The failure stopped the engine, so this refuses too, usually with an error that wraps it (#2803).
                catch (Exception cleanup) when (failure != null)
                {
                    if (!ReferenceEquals(cleanup.InnerException, failure)) failure.Attach(SecondaryFailure.SharedRelease, cleanup);
                }
            }
        }

        private void WriteFileVersion(Stream writer, byte version, bool checkpointStops)
        {
            Exception failure = null;
            var ownsFailure = false;
            using (UninterruptedLock.Enter(writer))
            {
                _state.ThrowIfStopped();
                // The header is saved in the log first.
                this.RequireOwnEmptyLog(writer);
                var stream = _dataPool.Writer.Value;
                using (UninterruptedLock.Enter(stream))
                {
                    try
                    {
                        var header = new PageBuffer(new byte[PAGE_SIZE], 0, 0);
                        stream.Position = 0;
                        stream.ReadRequired(header.Array, 0, PAGE_SIZE);
                        PageChecksum.Validate(header, 0);
                        _ = new HeaderPage(header);
                        var rawLog = ((ChecksummedWalStream)writer).RawStream;
                        var originalLength = rawLog.Length;
                        var compact = version >= HeaderPage.COMPACT_FILE_VERSION;
                        if (compact) this.CrashPoint("promotion-before-journal-write");
                        BeginHeaderJournal(header.Array, promotion: compact);
                        if (compact) this.CrashPoint("promotion-after-journal-flush");
                        header[HeaderPage.P_FILE_VERSION] = version;
                        if (version == HeaderPage.MVCC_FILE_VERSION) new WalRetirement().WriteHeader(header);
                        PageChecksum.Write(header);
                        stream.Position = 0;
                        if (compact) this.CrashPoint("promotion-before-header-write");
                        stream.Write(header.Array, 0, PAGE_SIZE);
                        if (compact) this.CrashPoint("promotion-after-header-write");
                        SyncPublishedHeader(stream);
                        if (compact) this.CrashPoint("promotion-after-header-flush");
                        rawLog.SetLength(originalLength);
                        if (compact) this.CrashPoint("promotion-before-journal-retire-flush");
                        SyncLogBarrier(rawLog);
                        if (compact) this.CrashPoint("promotion-after-journal-retire-flush");
                        _checksums.JournalBytes = 0;
                        FileVersion = version;
                    }
                    catch (Exception ex) when (!checkpointStops)
                    {
                        // Journal writes can fail before JournalBytes is recorded. Even then no
                        // later writer may append behind the partial footer.
                        // The journal is the only recovery copy of a header this write may have torn.
                        // Whatever the exception type, stop before releasing the writer: a rollback or
                        // another write must not append to (or truncate) the WAL behind it. The next
                        // open restores the header from the journal.
                        failure = ex as IOException ?? new IOException("File format promotion failed.", ex);
                        ownsFailure = _state.BeginStop(failure);
                    }
                }
            }
            if (failure != null)
            {
                _state.CompleteStop(failure, ownsFailure);
                throw failure;
            }
        }

        private void PreserveFileVersion(PageBuffer page)
        {
            // Both write paths own this writable/uncached page; no shared read frame is modified.
            if (page.ReadUInt32(BasePage.P_PAGE_ID) == 0 && page.ReadByte(BasePage.P_PAGE_TYPE) == (byte)PageType.Header)
            {
                page[HeaderPage.P_FILE_VERSION] = Math.Max(page[HeaderPage.P_FILE_VERSION], FileVersion);
            }
        }
    }
}
