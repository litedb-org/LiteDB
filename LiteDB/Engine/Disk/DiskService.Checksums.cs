using System;
using System.Collections.Generic;
using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        private readonly WalChecksum _checksums = new WalChecksum();
        internal bool ChecksumsEnabled => _checksums.Enabled;
        private readonly DataChecksumPolicy _dataChecksums = new DataChecksumPolicy();
        internal string ChecksumCoverage => ChecksumsEnabled ? (_dataChecksums.Mixed ? "Mixed" : "Complete") : "Legacy";
        internal uint LegacyLastPageID => _dataChecksums.LegacyLastPageID;
        internal WalRecoveryReport RecoveryReport { get; private set; }

        private void LoadChecksums(BufferSlice header, Stream data)
        {
            FileVersion = header[HeaderPage.P_FILE_VERSION];
            if ((FileVersion < HeaderPage.CHECKSUM_FILE_VERSION || FileVersion > HeaderPage.CURRENT_FILE_VERSION) && header.ReadUInt32(WalChecksum.MarkerPosition) != WalChecksum.HeaderMarker) return;
            PageChecksum.Validate(header, 0);
            if (FileVersion < HeaderPage.CHECKSUM_FILE_VERSION || FileVersion > HeaderPage.CURRENT_FILE_VERSION) throw LiteException.UnsupportedFileVersion(FileVersion);
            _dataChecksums.Load(header);
            var salt = WalGeneration.HeaderSalt(header);
            _checksums.Reset(salt);
            this.SelectWalGeneration(header, salt);
            this.RefuseForeignWal(header, data);
            _openedSalts = ForeignWal.AcceptedSalts(header);
            _openedRoot = ForeignWal.RetirementRoot(header);
            if (FileVersion >= HeaderPage.MVCC_FILE_VERSION && header.ReadInt64(WalRetirement.RootPosition) != 0)
            {
                var reader = this.RentLogToCheck();
                try { _checksums.Retirement = WalRetirement.Load(header, reader.RawStream, _checksums); }
                catch (PageChecksumException)
                {
                    this.RefuseContinuedWal(reader.RawStream, _openedSalts, _openedRoot);
                    throw;
                }
                finally { _logPool.Return(reader); }
            }
            else _checksums.Retirement = WalRetirement.Load(header, null, _checksums);
        }

        /// <summary>
        /// A header written by a two- or one-sync checkpoint can name a previous WAL chain that is still
        /// replayed (docs/checkpoint-modes.md). Choose the salt of the frames in use before reading any.
        /// </summary>
        private void SelectWalGeneration(BufferSlice header, byte[] salt)
        {
            var sequence = WalGeneration.RedoSequence(header);
            if (sequence == 0) return;
            var length = _logFactory.Exists() ? _logFactory.GetLength() : 0;
            byte[] generation;
            if (length < PAGE_SIZE) generation = WalGeneration.Select(header, null, 0);
            else
            {
                // Journal recovery already opened (and returned) this reader; reuse it.
                var reader = (ChecksummedWalStream)_logPool.Rent();
                try { generation = WalGeneration.Select(header, reader.RawStream, length); }
                finally { _logPool.Return(reader); }
            }
            _checksums.Reset(generation, salt, sequence);
        }

        private void StampDataPage(BufferSlice page)
        {
            if (!ChecksumsEnabled) return;
            if (page.ReadUInt32(BasePage.P_PAGE_ID) == 0)
            {
                Buffer.BlockCopy(_checksums.HeaderSalt, 0, page.Array, page.Offset + WalChecksum.SaltPosition, 16);
                // Four-sync files never carry a redo sequence: leave those reserved bytes untouched.
                if (_checksums.RedoSequence != 0 || WalGeneration.RedoSequence(page) != 0)
                    page.Write(_checksums.RedoSequence, WalGeneration.RedoSequencePosition);
                if (_generationCopy || page[WalGeneration.CopyFlagPosition] != 0)
                    page[WalGeneration.CopyFlagPosition] = _generationCopy ? WalGeneration.CopyFlag : (byte)0;
                page.Write(WalChecksum.HeaderMarker, WalChecksum.MarkerPosition);
                _dataChecksums.Write(page);
                // The witnesses in a log that goes with the engine are for this engine only.
                (LogIsVolatile ? new WalRetirement() : _checksums.Retirement).WriteHeader(page);
            }
            PageChecksum.Write(page);
        }

        private void MarkHeaderInvalid(BufferSlice header)
        {
            if (ChecksumsEnabled)
            {
                PageChecksum.Validate(header, 0);
                var original = new byte[PAGE_SIZE];
                Buffer.BlockCopy(header.Array, header.Offset, original, 0, PAGE_SIZE);
                BeginHeaderJournal(original);
            }
            header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            StampDataPage(header);
        }

        /// <summary>
        /// Drain legacy WAL first, then publish v10 with mixed page coverage.
        /// Only the header is overwritten; a bounded, synced header backup
        /// protects publication, including torn encrypted header writes.
        /// </summary>
        internal void EnableChecksums(ref HeaderPage header)
        {
            if (_readOnly || ChecksumsEnabled) return;
            using var truncate = (_signals as IWriteAdmissionSignals)?.TryEnterTruncate();
            if (_signals is IWriteAdmissionSignals && truncate == null)
                throw new InvalidOperationException("WAL conversion requires the only Shared participant.");
            this.RequireWritableStorage();
            using var structural = new StructuralScope(_signals);
            var stream = _dataPool.Writer.Value;
            var buffer = new PageBuffer(new byte[PAGE_SIZE], 0, 0);
            stream.Position = 0;
            stream.ReadRequired(buffer.Array, 0, PAGE_SIZE);
            var log = ((ChecksummedWalStream)this.WalWriter).RawStream;
            // Successful syncs are required before crossing the format boundary,
            // unless the log storage cannot sync at all (#2242): then the
            // ordered writes keep conversion process-crash safe only.
            stream.FlushToDisk();
            SyncLogBarrier(log);
            // 5.x does not use these bytes of the header, so nobody noticed when they are damaged. From now on they have a meaning.
            buffer[BasePage.P_IS_CONFIRMED] = 0;
            buffer[BasePage.P_PAGE_FORMAT] = PageChecksum.Legacy;
            HeaderJournal.BackupLegacyHeader(log, buffer.Array, SyncLogBarrier);
            BeginHeaderJournal(buffer.Array, conversion: true);
            buffer[HeaderPage.P_FILE_VERSION] = HeaderPage.CHECKSUM_FILE_VERSION;
            // The same for this byte. The copy above must still equal the header in the file.
            buffer[EnginePragmas.P_INDEX_ORDER_VERSION] = 0;
            _dataChecksums.InitializeMixed(header.LastPageID);
            _checksums.Reset(Guid.NewGuid().ToByteArray());
            StampDataPage(buffer);
            stream.Position = 0;
            stream.Write(buffer.Array, 0, PAGE_SIZE);
            SyncPublishedHeader(stream);
            SetLength(0, FileOrigin.Log);
            SyncLogBarrier(log);
            _logPool.DropReaders();
            _recoveredHeader = null;
            FileVersion = HeaderPage.CHECKSUM_FILE_VERSION;
            header = new HeaderPage(buffer);
            _cache.Clear();
        }

        /// <summary>
        /// Two- and one-sync checkpoints: the copied data was synced together with page 0, which already
        /// publishes the next salt. Start that generation; the WAL is truncated without a sync.
        /// </summary>
        internal void AdvanceWalGeneration() =>
            _checksums.Reset(_checksums.HeaderSalt, _checksums.HeaderSalt, _checksums.RedoSequence);

        /// <summary>
        /// Two- and one-sync checkpoints: page 0 with the copy flag first, then the pages, then page 0
        /// with salt succ(G) and the redo sequence of the copied chain G (docs/checkpoint-modes.md), all
        /// before the single data sync. Caller holds the data writer lock.
        /// </summary>
        private void CopyGeneration(Stream stream, IEnumerable<PageBuffer> pages)
        {
            try
            {
                this.BeginGenerationCopy(stream);
                this.WriteDataPages(stream, pages);
                this.WriteGenerationHeader(stream, final: true);
            }
            finally { _generationCopy = false; }
        }

        /// <summary>
        /// The first write of a two- or one-sync copy: page 0 with the copy flag, which every page 0 of
        /// the copy keeps until the final header. Damaged redo next to it is never discarded.
        /// </summary>
        private void BeginGenerationCopy(Stream stream)
        {
            _generationCopy = true;
            this.WriteGenerationHeader(stream, final: false);
        }

        private bool _generationCopy;

        private void WriteGenerationHeader(Stream stream, bool final)
        {
            var header = new PageBuffer(new byte[PAGE_SIZE], 0, 0) { Position = 0 };
            stream.Position = 0;
            stream.ReadRequired(header.Array, 0, PAGE_SIZE);
            PageChecksum.Validate(header, 0);
            if (final)
            {
                _generationCopy = false;
                _checksums.Publish(WalGeneration.Successor(_checksums.Salt), checked((uint)_checksums.Sequence));
            }
#if DEBUG || TESTING
            // Like every page the checkpoint writes to the data file.
            Reachability.FaultPoint("SimulateDataWriteFail");
            _state.SimulateDataWriteFail?.Invoke(header);
#endif
            this.CrashPoint("checkpoint-before-page-write");
            this.PreserveFileVersion(header);
            this.StampDataPage(header);
            stream.Position = 0;
            stream.Write(header.Array, 0, PAGE_SIZE);
            _dataWriteback.Written(stream, PAGE_SIZE);
            this.CrashPoint("checkpoint-after-page-write");
            this.CheckpointStage("data-page");
        }

        /// <summary>Called only after checkpoint synced all data, before recycling the WAL.</summary>
        internal void RotateWalSalt()
        {
            if (!ChecksumsEnabled) return;
            var stream = _dataPool.Writer.Value;
            var header = new PageBuffer(new byte[PAGE_SIZE], 0, 0);
            stream.Position = 0;
            stream.ReadRequired(header.Array, 0, PAGE_SIZE);
            PageChecksum.Validate(header, 0);
            _checksums.Reset(Guid.NewGuid().ToByteArray());
            StampDataPage(header);
            stream.Position = 0;
            stream.Write(header.Array, 0, PAGE_SIZE);
            SyncPublishedHeader(stream);
        }

        internal void DiscardWalTail(long end, bool invalidTail)
        {
            var bytes = (GetFileLength(FileOrigin.Log) - end) / PAGE_SIZE * WalChecksum.FrameSize + _logTrailingLength;
            RecoveryReport = new WalRecoveryReport(bytes, invalidTail);
            if (!_readOnly)
            {
                this.RequireWritableStorage();
                using var structural = new StructuralScope(_signals);
                SetLength(end, FileOrigin.Log);
                SyncLogBarrier(this.WalWriter);
                _logPool.DropReaders();
            }
            else _logLength = end - PAGE_SIZE;
            _logTrailingLength = 0;
        }

        internal void FinishWalRecovery(WalRecovery recovery)
        {
            // Neither file is changed yet.
            if (recovery.Sequence < _checksums.Retirement.Sequence || this.EndsInTail(recovery)) this.RefuseContinuedWal();
            _openedSalts = null;
            recovery.RequireRetirement(_checksums.Retirement);
            if (this.EndsInTail(recovery))
                DiscardWalTail(recovery.ConfirmedEnd, recovery.InvalidTail || _logTrailingLength != 0);
            _checksums.Recovered(recovery.Sequence, recovery.ConfirmedEnd);
        }

        private bool EndsInTail(WalRecovery recovery) =>
            recovery.InvalidTail || recovery.ConfirmedEnd < GetFileLength(FileOrigin.Log) || _logTrailingLength != 0;

        internal void ForgetWalTransaction(uint transactionID)
        {
            if (!_writer.IsValueCreated) return;
            using (UninterruptedLock.Enter(this.WalWriter)) _checksums.Forget(transactionID);
        }

        /// <summary>
        /// A checkpoint that fails while it holds the WAL writer publishes the stop before releasing
        /// it: a commit waiting for the writer must not append behind what the failed checkpoint left
        /// (a torn retirement record, a reserved slot it never wrote, an outstanding header journal).
        /// Returns whether the stop was begun; teardown follows once the locks are released.
        /// </summary>
        internal bool BeginCheckpointStop(Exception exception, bool closing, out bool owned)
        {
            owned = false;
#if DEBUG || TESTING
            if (_state.DeferCheckpointStop) return false;
#endif
            owned = _state.BeginStop(exception);
            // Close marks the engine disposed before checkpointing, so BeginStop
            // deliberately declines ownership there. Its structural unwind must
            // still never clear the mapped fence after a failed final checkpoint.
            if (closing) _state.CloseCheckpointFailure = exception;
            // Without a stop, the record keeps the close from retrying on the failed handle. The close's own
            // checkpoint is the last one. A log that goes with the engine has no other copy: whatever failed counts.
            else if (!owned && (exception is IOException || exception is UnauthorizedAccessException || LogIsVolatile)) this.RecordWriteFailure("A checkpoint", exception);
            (_signals as IWriteAdmissionSignals)?.FenceUncertain();
            return true;
        }

        internal void StopAfterCheckpointFailure(Exception exception, bool begun, bool owned)
        {
            if (begun) _state.CompleteStop(exception, owned);
            else _state.Stop(exception);
        }
    }
}
