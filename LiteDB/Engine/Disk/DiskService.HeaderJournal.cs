using System;
using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        private byte[] _recoveredHeader;

        private void BeginHeaderJournal(byte[] header, bool conversion = false, bool promotion = false,
            uint? verifiedBody = null, int barriers = 4)
        {
            // No recovery ever reads a log that goes with the engine: get the space for the header instead.
            this.ReserveCheckpointSpace(Array.Empty<PagePosition>());
            if (LogIsVolatile && !conversion) return;
            // Every caller overwrites existing data or its sole header. Commit
            // fallback may lose recent transactions, but a failed sync must never
            // let an in-place overwrite proceed without durable recovery information.
            // Storage that cannot sync at all proceeds in write order (#2242).
            if (_checksums.JournalBytes != 0)
            {
                SyncLogBarrier(this.WalWriter);
                return;
            }
            var log = ((ChecksummedWalStream)this.WalWriter).RawStream;
            // Keep the footer aligned too: released engines trim unaligned WAL
            // tails before checking the primary header's newer format version.
            if (ChecksumsEnabled)
            {
                WalPadding.Pad(log, log.Length / WalChecksum.FrameSize * WalChecksum.FrameSize, initialize: true);
                // A persisted footer must never depend on padding that existed
                // only in cache when its own write reached the device. A flagged
                // single-barrier footer is instead obsolete when its prefix differs
                // (docs/checkpoint-modes.md).
                if (barriers == 4) SyncLogBarrier(log);
            }
            HeaderJournal.Write(log, header, conversion, _checksums, promotion, SyncLogBarrier, verifiedBody,
                singleBarrier: barriers != 4);
            _checksums.JournalBytes = HeaderJournal.Size;
            if (barriers == 1)
            {
                // Mode 1: the footer reaches the operating system only (process-crash safe).
                log.Flush();
                return;
            }
            SyncLogBarrier(log);
            SyncLogName();
        }

        private void PrepareCheckpointHeader(uint? verifiedBody = null, int barriers = 4)
        {
            var header = new byte[PAGE_SIZE];
            var data = _dataPool.Writer.Value;
            data.Position = 0;
            data.ReadRequired(header, 0, header.Length);
            if (ChecksumsEnabled) PageChecksum.Validate(new BufferSlice(header, 0, PAGE_SIZE), 0);
            BeginHeaderJournal(header, verifiedBody: verifiedBody, barriers: barriers);
        }

        private void RecoverHeaderJournal(ref byte[] header, Stream primary)
        {
            if (!_logFactory.Exists() || this.LogLengthToCheck() < PAGE_SIZE) return;
            var reader = this.RentLogToCheck();
            var cut = false;
            try
            {
                var journal = HeaderJournal.Read(reader.RawStream);
                if (journal == null) return;
                // Reuse the opening readers: constructing an encrypted stream
                // derives its key again, and validation must not write or sync.
                try { journal.ValidatePrimary(reader.RawStream, primary, header); }
                catch (HeaderJournal.PrimaryRefusedException ex)
                {
                    Reachability.Sometimes("refusal:foreign-wal");
                    throw this.KeepLog(ex.Message, unread: ex);
                }
                var published = journal.IsPublished(header);
                // Unsealed conversion records followed by legacy commits: recover
                // the whole WAL by legacy rules; conversion restarts after checkpoint.
                if (journal.LegacyTail) return;
                journal.ValidateCheckpointWal(reader.RawStream, published ? header : journal.Header, published);
                // A valid footer binds its prefix, not pages appended after it. Refuse
                // foreign formats before repairing the primary. A prepared record's
                // unrecognized confirmation is not proven to belong to the journal;
                // inspect its identifiable pages before excluding it from legacy replay.
                // Validated journal records are not legacy replay pages;
                // intent-only redo and published modern headers keep their own recovery rules.
                if (journal.Legacy && !published && !journal.IntentOnly)
                {
                    this.RejectConvertedWal(null, reader.RawStream.Length - journal.FooterBytes, reader);
                    if (journal.Prepared)
                        this.RejectPreparedForeignTail(reader.RawStream, journal.Position + PAGE_SIZE);
                }
                var obsolete = this.RefuseForeignWal(journal, published ? header : journal.Header, header, published, reader.RawStream, primary);
                // An intent-only journal proves the primary still matches the
                // legacy header. Keep those exact bytes: rewriting the intent
                // metadata here can tear an AES block without sealed redo to
                // repair it after another crash.
                if (!published && !journal.IntentOnly)
                {
                    header = journal.RestorePrimary();
                    _recoveredHeader = header;
                    LOG("Recovering database header from the durable WAL header journal", "RECOVERY");
                }
                _checksums.JournalBytes = journal.Legacy && published ? reader.RawStream.Length : journal.FooterBytes;
                if (journal.ConfirmsLegacyBackup && !published && journal.FooterBytes != 0)
                    _checksums.LegacyConfirmationPosition = journal.Position - PAGE_SIZE;
                // Validate a published witness root before retiring the only
                // header recovery copy. CRC-valid malformed root metadata must
                // fail without changing either source, including this footer.
                if (header[HeaderPage.P_FILE_VERSION] >= HeaderPage.MVCC_FILE_VERSION)
                {
                    var verifier = new WalChecksum();
                    var salt = new byte[16];
                    Buffer.BlockCopy(header, WalChecksum.SaltPosition, salt, 0, salt.Length);
                    verifier.Reset(salt);
                    WalRetirement.Load(new BufferSlice(header, 0, PAGE_SIZE), reader.RawStream, verifier);
                }
                if (_readOnly) return;
                this.RequireWritableStorage();

                using var structural = new StructuralScope(_signals);
                // Repair and sync the header before removing its recovery copy.
                // Legacy redo stays until checkpoint also repairs converted pages.
                var data = _dataPool.Writer.Value;
                if (_recoveredHeader != null || published)
                {
                    // Make an OS-cached recovery copy durable before repairing its primary.
                    SyncLogBarrier(((ChecksummedWalStream)this.WalWriter).RawStream);
                    SyncLogDirectory();
                    this.CrashPoint("promotion-recovery-before-header-write");
                    data.Position = 0;
                    if (_recoveredHeader != null) data.Write(header, 0, header.Length);
                    else
                    {
                        // A published header can be a page that only the cache still has: a process that was
                        // killed right after a failed sync had no time to write it again.
                        var hidden = data is AesStream ? PAGE_SIZE : 0;
                        Rewrite(data, hidden, hidden + PAGE_SIZE);
                    }
                    this.CrashPoint("promotion-recovery-after-header-write");
                }
                SyncPublishedHeader(data);
                this.CrashPoint("promotion-recovery-after-header-flush");
                if (journal.Legacy && !published) return;
                var writer = ((ChecksummedWalStream)this.WalWriter).RawStream;
                // The frames of an obsolete generation go with the footer that proves they were copied.
                if (obsolete) RecoveryReport = new WalRecoveryReport(journal.Position / WalChecksum.FrameSize * WalChecksum.FrameSize, true);
                cut = true;
                writer.SetLength(journal.Legacy || obsolete ? 0 : WalPadding.AlignedLength(journal.Position));
                SyncLogBarrier(writer);
                _checksums.JournalBytes = 0;
                _recoveredHeader = null;
            }
            finally
            {
                // Its buffer can still have what the log held before it was cut.
                if (cut) _logPool.Close(reader);
                else _logPool.Return(reader);
            }
        }

        private void ReadRecoveredHeader(byte[] bytes, long position, FileOrigin origin)
        {
            if (origin == FileOrigin.Data && position == 0 && _recoveredHeader != null)
                Buffer.BlockCopy(_recoveredHeader, 0, bytes, 0, PAGE_SIZE);
        }
    }
}
