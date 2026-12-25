using System;
using System.Collections.Generic;
using System.IO;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using Xunit;

namespace LiteDB.Tests.Internals
{
    /// <summary>The same as FailedSyncReopen_Tests on real files.</summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class FailedSyncFiles_Tests
    {
        private static readonly DateTime Mark = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static LiteEngine Open(string file, string password) =>
            new LiteEngine(new EngineSettings { Filename = file, Password = password, BypassDirectHost = true });

        /// <summary>
        /// An engine opens a database with commits in its log, and its first sync of the log fails. The bytes may be
        /// missing on the device now, so that engine writes them again: the time stamp of the file, set at the failed
        /// sync, tells.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void The_log_is_written_again_after_the_first_sync_of_an_open_failed(string password)
        {
            using var file = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            using (var db = new LiteDatabase(Open(file.Filename, password)))
            {
                db.Pragma("CHECKPOINT", 0);
                for (var i = 0; i < 5; i++) db.GetCollection("c").Insert(new BsonDocument { ["_id"] = i });
            }
            Assert.True(new FileInfo(log).Length > 0);
            var failed = false;
            NativeFileSync.SimulateErrno = path =>
            {
                if (failed || path != log) return 0;
                failed = true;
                File.SetLastWriteTimeUtc(log, Mark);
                return 5;
            };
            try
            {
                Assert.ThrowsAny<Exception>(() =>
                {
                    using var db = new LiteDatabase(Open(file.Filename, password));
                    db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 100 });
                });
                Assert.True(failed);
                Assert.NotEqual(Mark, File.GetLastWriteTimeUtc(log));
            }
            finally { NativeFileSync.SimulateErrno = null; }
        }

        /// <summary>A reader cannot write bytes again, so it must not be the one that gets the error of a failing device.</summary>
        [Fact]
        public void Opening_a_complete_encrypted_file_syncs_nothing()
        {
            using var file = new TempFile();
            var synced = new List<string>();
            NativeFileSync.SimulateErrno = path =>
            {
                if (Path.GetFileName(path) == Path.GetFileName(file.Filename)) synced.Add(path);
                return 0;
            };
            try
            {
                void Create(FileAccess access)
                {
                    using var stream = new AesStream("secret", new FileStream(file.Filename, FileMode.OpenOrCreate, access), allowRecovery: false);
                }
                Create(FileAccess.ReadWrite);
                Assert.Single(synced); // it wrote the salt
                Create(FileAccess.Read);
                Create(FileAccess.ReadWrite);
                Assert.Single(synced);
                using (var stream = new FileStream(file.Filename, FileMode.Open)) stream.SetLength(100); // a creation that was cut off
                Create(FileAccess.ReadWrite);
                Assert.Equal(2, synced.Count);
            }
            finally { NativeFileSync.SimulateErrno = null; }
        }
    }
}
