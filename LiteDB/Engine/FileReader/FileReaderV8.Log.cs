using System;
using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class FileReaderV8
    {
        /// <summary>
        /// Load log file to build index map (wal map index)
        /// </summary>
        private void LoadIndexMap()
        {
            var buffer = new PageBuffer(new byte[PAGE_SIZE], 0, 0);
            var transactions = new Dictionary<uint, List<PagePosition>>();
            var currentPosition = 0L;
            var pageInfo = new PageInfo { Origin = FileOrigin.Log };
            var creation = this.ReadCreationTime();
            var isForeign = false;
            var blankPages = 0;
            var lostPages = 0;

            _logStream.Position = 0;

            while (!isForeign && _logStream.Position < _logStream.Length)
            {
                try
                {
                    _logStream.Position = pageInfo.Position = currentPosition;

                    var read = _logStream.ReadFully(buffer.Array, buffer.Offset, PAGE_SIZE);

                    if (buffer.IsBlank())
                    {
                        // this should not happen, but if it does, it means there's a zeroed page in the file
                        // just skip it
                        blankPages++;
                        continue;
                    }

                    // Blank pages at the end were never written
                    lostPages += blankPages;
                    blankPages = 0;

                    var pageID = buffer.ReadUInt32(BasePage.P_PAGE_ID);
                    var isConfirmed = buffer.ReadBool(BasePage.P_IS_CONFIRMED);
                    var transactionID = buffer.ReadUInt32(BasePage.P_TRANSACTION_ID);

                    pageInfo.PageID = pageID;
                    pageInfo.ColID = buffer.ReadUInt32(BasePage.P_COL_ID);

                    ENSURE(read == PAGE_SIZE, "Page position {0} read only than {1} bytes (instead {2})", currentPosition, read, PAGE_SIZE);

                    // The open refuses this log for it, and a commit can miss this page
                    if (transactionID == uint.MaxValue) this.HandleError($"Log page {currentPosition / PAGE_SIZE} has an impossible transaction ID: changes of page {pageID} are lost, or those of its whole transaction", pageInfo);

                    var position = new PagePosition(pageID, currentPosition);

                    if (transactions.TryGetValue(transactionID, out var list))
                    {
                        list.Add(position);
                    }
                    else
                    {
                        transactions[transactionID] = new List<PagePosition> { position };
                    }

                    if (isConfirmed && pageID == 0 && IsHeader(buffer) && creation.HasValue && buffer.ReadInt64(HeaderPage.P_CREATION_TIME) != creation &&
                        HeaderPage.IsCreationTime(buffer.ReadInt64(HeaderPage.P_CREATION_TIME)))
                    {
                        isForeign = true;
                    }
                    else if (isConfirmed)
                    {
                        if (pageID == 0 && IsHeader(buffer) && !HeaderPage.IsCreationTime(buffer.ReadInt64(HeaderPage.P_CREATION_TIME)))
                        {
                            this.HandleError($"Log page {currentPosition / PAGE_SIZE} is a file header with an impossible creation time", pageInfo);
                        }

                        // 5.x can use the ID of a finished transaction again after a crash, so finish each one here
                        _commits++;
                        foreach (var page in transactions[transactionID]) this.UseLogPage(page);
                        transactions.Remove(transactionID);
                    }
                }
                catch (Exception ex)
                {
                    this.HandleError(ex, pageInfo);
                }
                finally
                {
                    currentPosition += PAGE_SIZE;
                }
            }

            // As the open does: the pages of another database must not replace the documents
            if (isForeign) throw WalIndexService.LegacyForeignLog();

            if (lostPages > 0) this.HandleError($"{lostPages} pages in the log are blank: their changes are lost, or those of their whole transaction", new PageInfo { Origin = FileOrigin.Log });

            // A crash leaves such pages too
            foreach (var transaction in transactions)
            {
                this.HandleError($"Transaction {transaction.Key} has no commit in the log: its changes of {transaction.Value.Count} pages are not used", new PageInfo { Origin = FileOrigin.Log, PageID = transaction.Value[0].PageID, Position = transaction.Value[0].Position });
            }
        }

        /// <summary>
        /// When the database was created, or null if its header does not say it: then the log can still have a good one.
        /// </summary>
        private long? ReadCreationTime()
        {
            var header = new PageBuffer(new byte[PAGE_SIZE], 0, 0);

            _dataStream.Position = 0;

            // Other damaged fields do not make this one doubtful
            if (_dataStream.ReadFully(header.Array, 0, PAGE_SIZE) != PAGE_SIZE || !HasSignature(header)) return null;

            var ticks = header.ReadInt64(HeaderPage.P_CREATION_TIME);

            return HeaderPage.IsCreationTime(ticks) ? ticks : (long?)null;
        }

        private static bool IsHeader(PageBuffer page)
        {
            return page.ReadUInt32(BasePage.P_PAGE_ID) == 0 && page.ReadByte(BasePage.P_PAGE_TYPE) == (byte)PageType.Header && HasSignature(page);
        }

        private static bool HasSignature(PageBuffer page)
        {
            return page.ReadString(HeaderPage.P_HEADER_INFO, HeaderPage.HEADER_INFO.Length) == HeaderPage.HEADER_INFO;
        }
    }
}
