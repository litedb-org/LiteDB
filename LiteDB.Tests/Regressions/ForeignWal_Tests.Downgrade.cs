using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    public partial class ForeignWal_Tests
    {
        [Theory]
        [MemberData(nameof(Passwords))]
        public void Interrupted_checkpoint_of_a_released_engine_behind_conversion_records_continues(string password)
        {
            // The conversion stopped behind its sealed records. 5.x then committed a transaction with one more page,
            // and its checkpoint stopped before it emptied the log: the header of the data file is the newer one.
            var data = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db");
            var sealedLog = ConvertedWalFiles.Plaintext(LegacyRecords(data, new byte[0], password, confirmed: true)
                .First(x => HeaderJournal.Read(new MemoryStream(ConvertedWalFiles.Plaintext(x.Wal, password))) is var j && !j.Prepared).Wal, password);
            var primary = ConvertedWalFiles.Plaintext(data, password);
            byte[] Committed(uint id, bool confirmed, Action<BufferSlice> change)
            {
                var bytes = new byte[PAGE_SIZE];
                var page = new BufferSlice(bytes, 0, PAGE_SIZE);
                if (id == 0) Buffer.BlockCopy(primary, 0, bytes, 0, PAGE_SIZE);
                page.Write(id, BasePage.P_PAGE_ID);
                change(page);
                page.Write(2u, BasePage.P_TRANSACTION_ID);
                page.Write(confirmed, BasePage.P_IS_CONFIRMED);
                return bytes;
            }
            byte[] Copied(byte[] page)
            {
                var bytes = (byte[])page.Clone();
                new BufferSlice(bytes, 0, PAGE_SIZE).Write(uint.MaxValue, BasePage.P_TRANSACTION_ID);
                bytes[BasePage.P_IS_CONFIRMED] = 0;
                return bytes;
            }
            var last = LastPage(data, password) + 1;
            // An empty page that waits in the free list, as after a drop.
            var added = Committed(last, false, x =>
            {
                x.Write(uint.MaxValue, BasePage.P_PREV_PAGE_ID);
                x.Write(uint.MaxValue, BasePage.P_NEXT_PAGE_ID);
                x.Write(uint.MaxValue, BasePage.P_COL_ID);
                x.Write((ushort)PAGE_HEADER_SIZE, BasePage.P_NEXT_FREE_POSITION);
                x[BasePage.P_HIGHEST_INDEX] = byte.MaxValue;
            });
            var header = Committed(0, true, x =>
            {
                x.Write(last, HeaderPage.P_LAST_PAGE_ID);
                x.Write(last, HeaderPage.P_FREE_EMPTY_PAGE_ID);
                x.Write(123, EnginePragmas.P_USER_VERSION);
            });
            var log = sealedLog.Concat(added).Concat(header).ToArray();
            var copied = Copied(header).Concat(primary.Skip(PAGE_SIZE)).Concat(Copied(added)).ToArray();
            // Before, within and behind the header's copy.
            foreach (var image in new[] { primary, copied })
            foreach (var connection in new[] { "read-only", "direct" })
            {
                using var dataStream = new MemoryStream();
                using var logStream = new MemoryStream();
                Encrypt(dataStream, image, password);
                Encrypt(logStream, log, password);
                using var files = new Pair(password);
                files.Install(dataStream.ToArray(), logStream.ToArray());
                using (var db = new LiteDatabase(new ConnectionString
                    { Filename = files.Filename, Password = password, ReadOnly = connection == "read-only", LegacyIndexScan = connection == "read-only" }))
                    db.UserVersion.Should().Be(123);
                if (connection == "read-only") files.AssertUnchanged();
            }
        }

        private static void Encrypt(MemoryStream target, byte[] plain, string password)
        {
            if (password == null) { target.Write(plain, 0, plain.Length); return; }
            using var stream = new AesStream(password, new NonClosingStream(target));
            stream.Position = 0;
            stream.Write(plain, 0, plain.Length);
        }
    }
}
