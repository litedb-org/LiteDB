using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    /// <summary>
    /// #2785: a log of another WAL generation was cut as an invalid tail, also when it was the only copy of its commits.
    /// </summary>
    [Trait("Category", "IoSafety")]
    public partial class ForeignWal_Tests
    {
        private const int Documents = 60;

        // An explicit one-file request is refused on .NET Framework and on platforms without mapped Shared.
        private static string[] Connections => LiteDB.Client.Shared.SharedProtocolDefaults.OneFile
            ? new[] { "direct", "shared", "shared-one-file", "read-only" } : new[] { "direct", "shared", "read-only" };

        public static IEnumerable<object[]> Opens()
        {
            foreach (var password in new[] { null, "wal-secret" })
            foreach (var connection in Connections)
                yield return new object[] { password, connection };
        }

        public static IEnumerable<object[]> Passwords() => new[] { new object[] { null }, new object[] { "wal-secret" } };

        [Theory]
        [MemberData(nameof(Opens))]
        public void Log_of_another_database_is_kept_and_refused(string password, string connection)
        {
            using var files = new Pair(password);
            var (data, wal) = Crash(password, 1);
            files.Install(Crash(password, 2, checkpoint: true).Data, wal);
            files.RefusesTwice(connection);
            files.Install(data, wal);
            files.Values(connection).Should().Equal(Enumerable.Repeat(1, Documents), "the log's own data file still replays it");
        }

        [Theory]
        [MemberData(nameof(Opens))]
        public void Log_beside_an_older_copy_of_its_data_file_is_kept_and_refused(string password, string connection)
        {
            using var files = new Pair(password);
            var pair = Generations(password);
            files.Install(pair.OldData, pair.NewWal);
            files.RefusesTwice(connection);
            files.Install(pair.NewData, pair.NewWal);
            files.Values(connection).Should().Equal(Enumerable.Repeat(3, Documents));
        }

        [Theory]
        [MemberData(nameof(Opens))]
        public void Log_without_its_data_file_is_kept_and_no_database_is_created(string password, string connection)
        {
            using var files = new Pair(password);
            var (data, wal) = Crash(password, 1);
            foreach (var empty in new[] { false, true })
            {
                files.Install(empty ? new byte[0] : null, wal);
                if (connection == "read-only")
                    files.Open(connection).Should().BeAssignableTo<LiteException>().Which.ErrorCode.Should().Be(
                        empty ? LiteException.INVALID_DATABASE : LiteException.FILE_NOT_FOUND);
                else files.RefusesTwice(connection);
                files.AssertUnchanged();
            }
            files.Install(data, wal);
            files.Values(connection).Should().Equal(Enumerable.Repeat(1, Documents));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Refusal_names_the_log_and_what_to_do(bool orphan)
        {
            using var files = new Pair(null);
            files.Install(orphan ? null : Crash(null, 2, checkpoint: true).Data, Crash(null, 1).Wal);
            files.Open("direct").Should().BeOfType<LiteException>().Which.Message.Should()
                .Contain("committed transactions").And.Contain("'test-log.db'").And.Contain("The log was not changed")
                .And.Contain("deleted, replaced or restored without its log, put back").And.Contain("move the log to a safe place");
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Auto_rebuild_does_not_get_past_the_refusal(string password)
        {
            using var files = new Pair(password);
            files.Install(Crash(password, 2, checkpoint: true).Data, Crash(password, 1).Wal);
            for (var i = 0; i < 2; i++)
            {
                var error = Xunit.Record.Exception(() => new LiteDatabase(new ConnectionString
                    { Filename = files.Filename, Password = password, AutoRebuild = true }).Dispose());
                error.Should().BeAssignableTo<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATABASE);
                files.AssertUnchanged();
            }
        }

        [Fact]
        public void Commit_that_only_changed_the_header_is_kept()
        {
            using var file = new Pair(null);
            byte[] old, data, wal;
            using (var db = file.Database("direct"))
            {
                db.CheckpointSize = 0;
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                db.Checkpoint();
                old = Pair.Read(file.Filename);
                db.Checkpoint();
                db.GetCollection("docs").Update(new BsonDocument { ["_id"] = 1 });
                db.Checkpoint();
                db.UserVersion = 77;
                data = Pair.Read(file.Filename);
                wal = Pair.Read(file.LogName);
            }
            file.Install(old, wal);
            file.RefusesTwice("direct");
            file.Install(data, wal);
            using var again = file.Database("direct");
            again.UserVersion.Should().Be(77);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Released_engine_log_beside_a_converted_data_file_is_kept(bool orphan)
        {
            using var files = new Pair(null);
            var wal = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain-log.db");
            files.Install(orphan ? null : Crash(null, 2, checkpoint: true).Data, wal);
            files.RefusesTwice("direct");
            if (!orphan) files.RefusesTwice("read-only");
        }

        [Fact]
        public void Encrypted_log_beside_a_plain_data_file_is_kept()
        {
            using var files = new Pair(null);
            files.Install(Crash(null, 2, checkpoint: true).Data, Crash("wal-secret", 1).Wal);
            files.RefusesTwice("direct");
            files.Install(null, Crash("wal-secret", 1).Wal);
            files.RefusesTwice("direct");
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Log_with_only_uncommitted_frames_is_still_cut(string password)
        {
            using var files = new Pair(password);
            var wal = Crash(password, 1).Wal;
            // Without the last frame, the confirmation, nothing in the log was ever acknowledged.
            var frames = (wal.Length - Preamble(password)) / WalChecksum.FrameSize;
            files.Install(Crash(password, 2, checkpoint: true).Data,
                wal.Take(Preamble(password) + (frames - 1) * WalChecksum.FrameSize).ToArray());
            files.Values("direct").Should().Equal(Enumerable.Repeat(2, Documents));
            files.AssertNoExtraFiles();
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Torn_tail_of_the_own_log_is_still_cut(string password)
        {
            using var files = new Pair(password);
            var pair = Crash(password, 3);
            // The last frame is the confirmation of the update; the documents before it are checkpointed.
            files.Install(pair.Data, pair.Wal.Take(Preamble(password) + (pair.Wal.Length - Preamble(password)) / 2 / 16 * 16).ToArray());
            files.Values("direct").Should().Equal(Enumerable.Repeat(0, Documents));
            files.AssertNoExtraFiles();
        }

        [Fact]
        public void Released_engine_log_with_records_of_this_engine_beside_another_database_is_kept()
        {
            var plain = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db");
            var wal = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain-log.db");
            using var data = new RecordingStream(plain);
            using var log = new RecordingStream(wal);
            // Every log that an interrupted first open leaves: with the checkpoint's footer, then conversion records.
            var images = Record(data, log, () => new LiteEngine(Settings(data, log, null, 4)).Dispose());
            var logs = images.Select(x => x.Wal).Where(x => x.Length > wal.Length).ToArray();
            logs.Should().NotBeEmpty("the checkpoint appended its footer to the 5.x log");
            using var files = new Pair(null);
            var other = Crash(null, 2, checkpoint: true).Data;
            foreach (var image in logs)
            {
                files.Install(other, image);
                files.RefusesTwice("direct");
            }
        }
    }
}
