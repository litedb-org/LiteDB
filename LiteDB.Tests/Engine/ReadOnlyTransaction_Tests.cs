using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Regressions;
using Xunit;
#pragma warning disable CS0618 // the ordinary 5.0.21 calls are the subject

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// 5.0.21 accepted BeginTrans, Commit and Rollback on a read-only connection, in Direct and in Shared
    /// mode, so code that reads in a transaction worked there. Its writes failed at Commit; they are
    /// refused when made now.
    /// </summary>
    public class ReadOnlyTransaction_Tests
    {
        public enum Mode { Direct, TwoFileShared, OneFileShared }

        [Theory]
        [InlineData(Mode.Direct, null, false)]
        [InlineData(Mode.Direct, "secret", false)]
        [InlineData(Mode.Direct, null, true)]
        [InlineData(Mode.TwoFileShared, null, false)]
        [InlineData(Mode.TwoFileShared, "secret", false)]
        [InlineData(Mode.TwoFileShared, null, true)]
        public void A_read_only_connection_accepts_a_transaction(Mode mode, string password, bool legacy) => Check(mode, password, legacy);

#if NET8_0_OR_GREATER
        [OneFileTheory]
        [InlineData(null, false)]
        [InlineData("secret", false)]
        [InlineData(null, true)]
        public void A_read_only_one_file_shared_connection_accepts_a_transaction(string password, bool legacy) =>
            Check(Mode.OneFileShared, password, legacy);
#endif

        private static void Check(Mode mode, string password, bool legacy)
        {
            using var file = new TempFile();
            var log = FileHelper.GetLogFile(file.Filename);
            if (legacy)
            {
                File.WriteAllBytes(file.Filename, ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain.db"));
                File.WriteAllBytes(log, ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain-log.db"));
            }
            else
            {
                using var seed = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: false));
                seed.GetCollection("rows").Insert(Enumerable.Range(1, 400).Select(id => new BsonDocument { ["_id"] = id }));
            }
            var before = File.ReadAllBytes(file.Filename);
            var logBefore = File.Exists(log) ? File.ReadAllBytes(log) : null;

            using (var db = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true)))
            {
                var rows = db.GetCollection("rows");
                db.Commit().Should().BeFalse("no transaction is open");
                db.Rollback().Should().BeFalse("no transaction is open");
                foreach (var commit in new[] { true, false })
                {
                    db.BeginTrans().Should().BeTrue();
                    db.BeginTrans().Should().BeFalse("one is open");
                    rows.Count().Should().Be(400);
                    foreach (var write in new Action[]
                    {
                        () => rows.Insert(new BsonDocument { ["_id"] = 1000 }),
                        () => rows.Update(new BsonDocument { ["_id"] = 1, ["changed"] = true }),
                        () => rows.Delete(1),
                    })
                        write.Should().Throw<IOException>().WithMessage("*read-only*");
                    rows.Invoking(x => x.EnsureIndex("other")).Should().Throw<NotSupportedException>().WithMessage("*read-only*");
                    rows.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(Enumerable.Range(1, 400), "a refused write leaves the transaction open");
                    (commit ? db.Commit() : db.Rollback()).Should().BeTrue();
                    (commit ? db.Commit() : db.Rollback()).Should().BeFalse("it has ended");
                }
                using (var transaction = db.BeginTransaction())
                {
                    transaction.GetCollection("rows").Count().Should().Be(400);
                    transaction.Commit();
                }
                // Not ended by the caller: closing the connection does.
                db.BeginTrans().Should().BeTrue();
                rows.Count().Should().Be(400);
            }
            File.ReadAllBytes(file.Filename).Should().Equal(before);
            (File.Exists(log) ? File.ReadAllBytes(log) : null).Should().Equal(logBefore);

            using var writer = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: false));
            writer.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1000 });
            writer.GetCollection("rows").Count().Should().Be(401);
        }

        /// <summary>
        /// FOR UPDATE has nothing to lock on a read-only connection. Commit must not write a commit record
        /// for it: without a log that failed, and in Direct mode it closed the engine for the whole process.
        /// </summary>
        [Theory]
        [InlineData(Mode.Direct, false)]
        [InlineData(Mode.Direct, true)]
        [InlineData(Mode.TwoFileShared, false)]
        [InlineData(Mode.TwoFileShared, true)]
        public void For_update_in_a_read_only_transaction_reads_and_commits(Mode mode, bool log) => CheckForUpdate(mode, log);

#if NET8_0_OR_GREATER
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void For_update_in_a_read_only_one_file_shared_transaction_reads_and_commits(bool log) =>
            CheckForUpdate(Mode.OneFileShared, log);
#endif

        private static void CheckForUpdate(Mode mode, bool withLog)
        {
            using var file = new TempFile();
            var log = FileHelper.GetLogFile(file.Filename);
            var prefix = withLog ? "" : "closed-";
            File.WriteAllBytes(file.Filename, ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", prefix + "plain.db"));
            if (withLog) File.WriteAllBytes(log, ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain-log.db"));
            var before = File.ReadAllBytes(file.Filename);
            var logBefore = withLog ? File.ReadAllBytes(log) : null;

            using (var db = new LiteDatabase(Connection(file.Filename, null, mode, readOnly: true)))
            {
                var rows = db.GetCollection("rows");
                foreach (var commit in new[] { true, false })
                {
                    db.BeginTrans().Should().BeTrue();
                    rows.Query().ForUpdate().ToList().Should().HaveCount(400);
                    using (var reader = db.Execute("SELECT $ FROM rows FOR UPDATE")) reader.ToEnumerable().Should().HaveCount(400);
                    rows.Invoking(x => x.Delete(1)).Should().Throw<IOException>().WithMessage("*read-only*");
                    rows.Count().Should().Be(400);
                    (commit ? db.Commit() : db.Rollback()).Should().BeTrue();

                    using var transaction = db.BeginTransaction();
                    transaction.GetCollection("rows").Query().ForUpdate().ToList().Should().HaveCount(400);
                    if (commit) transaction.Commit();
                    else transaction.Rollback();
                }
                rows.Query().ForUpdate().Count().Should().Be(400, "it also works without a transaction");
                using var second = new LiteDatabase(Connection(file.Filename, null, mode, readOnly: true));
                second.GetCollection("rows").Count().Should().Be(400);
            }
            File.ReadAllBytes(file.Filename).Should().Equal(before);
            (File.Exists(log) ? File.ReadAllBytes(log) : null).Should().Equal(logBefore);
        }

        private static ConnectionString Connection(string filename, string password, Mode mode, bool readOnly)
        {
            var connection = new ConnectionString { Filename = filename, Password = password, ReadOnly = readOnly };
            if (mode == Mode.Direct) return connection;
            connection.Connection = ConnectionType.Shared;
            connection.SharedOneFile = mode == Mode.OneFileShared;
            return connection;
        }
    }
}
