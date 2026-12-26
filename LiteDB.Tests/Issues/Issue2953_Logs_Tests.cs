using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>The rebuild finds the same commits in a 5.x log as a normal open.</summary>
    public class Issue2953_Logs_Tests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_page_after_a_blank_one_counts(bool rebuild)
        {
            var source = new DamagedLegacyFile();

            Value(source, rebuild, new byte[PAGE_SIZE], Commit(source, 'x', 7)).Should().Be('x');
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_transaction_ID_that_is_used_again_does_not_bring_old_pages_back(bool rebuild)
        {
            var source = new DamagedLegacyFile();
            // The last commit changes another page
            var other = source.Buffer(source.CollectionPageID(DamagedLegacyFile.Rows)).ToArray();
            Confirm(other, 2);

            Value(source, rebuild, Commit(source, 'x', 2), Commit(source, 'y', 1), other).Should().Be('y');
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void A_damaged_header_byte_without_a_meaning_in_5x_stays_without_one(ConnectionType connection)
        {
            var source = new DamagedLegacyFile();
            source.Header[EnginePragmas.P_INDEX_ORDER_VERSION] = 64;
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, source.Bytes);
            var log = FileHelper.GetLogFile(file.Filename);
            byte[] data, commits;

            using (var db = Issue2953_Tests.Open(file.Filename, null, connection))
            {
                for (var i = 0; i < 3; i++) db.GetCollection("rows").FindById(1)["_id"].AsInt32.Should().Be(1);
                // A process that ends now leaves the new version in the log
                data = Read(file.Filename);
                commits = File.Exists(log) ? Read(log) : new byte[0];
            }

            File.WriteAllBytes(file.Filename, data);
            File.WriteAllBytes(log, commits);
            using var reopened = Issue2953_Tests.Open(file.Filename, null, connection);
            reopened.GetCollection("rows").FindById(1)["_id"].AsInt32.Should().Be(1);
        }

        private static byte[] Read(string filename)
        {
            using var stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }

        /// <summary>The first letter of the payload of row 1, with these pages in the log.</summary>
        private static char Value(DamagedLegacyFile source, bool rebuild, params byte[][] log)
        {
            if (rebuild) source.Header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, source.Bytes);
            File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), log.SelectMany(x => x).ToArray());

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            File.Exists(backup.Name).Should().Be(rebuild);
            return db.GetCollection("rows").FindById(1)["payload"].AsString[0];
        }

        private static byte[] Commit(DamagedLegacyFile source, char value, uint transactionID)
        {
            var bytes = source.Buffer(source.RowAddress(1).PageID).ToArray();
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            var row = DamagedLegacyFile.Find(page, "name-001");
            bytes[row + DamagedLegacyFile.Find(page.Slice(row, PAGE_SIZE - row), "pppppppppp")] = (byte)value;
            Confirm(bytes, transactionID);
            return bytes;
        }

        private static void Confirm(byte[] page, uint transactionID)
        {
            new BufferSlice(page, 0, PAGE_SIZE).Write(transactionID, BasePage.P_TRANSACTION_ID);
            page[BasePage.P_IS_CONFIRMED] = 1;
        }
    }
}
