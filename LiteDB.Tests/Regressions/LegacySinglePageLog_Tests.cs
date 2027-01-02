using System.IO;
using System.Linq;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    public class LegacySinglePageLog_Tests
    {
        /// <summary>
        /// 5.0.21 was killed after a commit of the header alone. The reader that recovered that page kept it in its
        /// buffer, and the checkpoint right after the conversion read it as a frame of the new log.
        /// </summary>
        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void First_open_converts_a_log_of_one_page(ConnectionType connection)
        {
            using var file = new TempFile();
            var data = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-plain.db");
            var header = new BufferSlice(data, 0, PAGE_SIZE);
            // The migration of the indexes reaches this size with its first commit.
            header.Write(1, EnginePragmas.P_CHECKPOINT);
            var log = data.Take(PAGE_SIZE).ToArray();
            var commit = new BufferSlice(log, 0, PAGE_SIZE);
            commit.Write(2u, BasePage.P_TRANSACTION_ID);
            commit.Write(true, BasePage.P_IS_CONFIRMED);
            commit.Write(123, EnginePragmas.P_USER_VERSION);
            File.WriteAllBytes(file.Filename, data);
            File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), log);

            for (var i = 0; i < 2; i++)
            {
                using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Connection = connection, SharedOneFile = false });
                Assert.Equal(123, db.UserVersion);
                Assert.Equal(400, db.GetCollection("rows").Count());
            }
        }
    }
}
