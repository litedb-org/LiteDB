using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A process holds its native locks through the descriptor of the first connection, until the last one
    /// closes, also after the first one did. That descriptor was read-only when a read-only connection came
    /// first, and Linux and macOS then refuse the exclusive lock a rebuild needs. 5.0.21 rebuilds in each case.
    /// </summary>
    public partial class ReadOnlyThenRebuild_Tests
    {
        public enum Mode { DefaultShared, TwoFileShared }

        [Theory]
        [InlineData(Mode.DefaultShared, true)]
        [InlineData(Mode.DefaultShared, false)]
        [InlineData(Mode.TwoFileShared, true)]
        [InlineData(Mode.TwoFileShared, false)]
        public void A_writable_connection_rebuilds_after_a_read_only_one_was_first(Mode mode, bool closedBefore)
        {
            using var file = Create();
            var reading = new LiteDatabase(Connection(file.Filename, mode, readOnly: true));
            reading.GetCollection("rows").Count().Should().Be(400);
            // Closed at once, the default Shared mode keeps the participant for its linger time.
            if (closedBefore) reading.Dispose();
            using (var writing = new LiteDatabase(Connection(file.Filename, mode, readOnly: false)))
            {
                writing.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 401 });
                reading.Dispose();
                writing.Rebuild();
                writing.GetCollection("rows").Count().Should().Be(401);
                writing.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 402 });
                writing.Rebuild();
            }
            foreach (var readOnly in new[] { true, false })
            {
                using var next = new LiteDatabase(Connection(file.Filename, mode, readOnly));
                next.GetCollection("rows").Count().Should().Be(402);
            }
        }

        /// <summary>The refused rebuild changes nothing, also not what the next connection is compared with.</summary>
        [Theory]
        [InlineData(Mode.DefaultShared, false)]
        [InlineData(Mode.DefaultShared, true)]
        [InlineData(Mode.TwoFileShared, false)]
        [InlineData(Mode.TwoFileShared, true)]
        public void A_refused_read_only_rebuild_does_not_disturb_the_next_connection(Mode mode, bool inTransaction)
        {
            using var file = Create();
            using (var db = new LiteDatabase(Connection(file.Filename, mode, readOnly: true)))
            {
#pragma warning disable CS0618 // the ordinary 5.0.21 call
                if (inTransaction) db.BeginTrans().Should().BeTrue();
#pragma warning restore CS0618
                db.Invoking(x => x.Rebuild()).Should().Throw<IOException>().WithMessage("*read-only*");
                db.GetCollection("rows").Count().Should().Be(400);
            }
            foreach (var readOnly in new[] { true, false })
            {
                using var next = new LiteDatabase(Connection(file.Filename, mode, readOnly));
                next.GetCollection("rows").Count().Should().Be(400);
            }
        }

        /// <summary>
        /// The locks move to the writable connection's descriptor. Another descriptor, as another process has,
        /// meets every one of them before and after, and none once all connections are closed.
        /// </summary>
        [Theory]
        [InlineData(Mode.DefaultShared)]
        [InlineData(Mode.TwoFileShared)]
        public void The_process_keeps_every_native_lock_when_a_writable_connection_joins(Mode mode)
        {
            using var file = Create();
            using (var other = new DatabaseFileLock(file.Filename, readOnly: false, create: false, admission: true))
            {
                if (other.FolderKeyed) return; // one lock file for the folder, always open for writing
                bool[] Held() => new[]
                {
                    other.Conflicts(DatabaseFileLock.Admission), other.Conflicts(DatabaseFileLock.SharedParticipant),
                    other.Conflicts(DatabaseFileLock.Family), other.Conflicts(DatabaseFileLock.MappedFamily),
                    other.Conflicts(DatabasePathLock.DomainLength, 4 * DatabasePathLock.DomainLength),
                    other.Conflicts(DatabaseCoordinationLock.Start, DatabaseCoordinationLock.End - DatabaseCoordinationLock.Start)
                };
                bool[] first;
                using (var reading = new LiteDatabase(Connection(file.Filename, mode, readOnly: true)))
                {
                    reading.GetCollection("rows").Count().Should().Be(400);
                    first = Held();
                    first.Should().Contain(true);
                    using var writing = new LiteDatabase(Connection(file.Filename, mode, readOnly: false));
                    writing.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 401 });
                    Held().Should().Equal(first);
                    reading.Dispose();
                    Held().Should().Equal(first);
                }
                LiteDatabase.ReleaseIdle(file.Filename);
                Held().Should().OnlyContain(held => !held);
            }
        }

        private static TempFile Create()
        {
            var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("rows").Insert(Enumerable.Range(1, 400).Select(id => new BsonDocument { ["_id"] = id }));
            return file;
        }

        private static ConnectionString Connection(string filename, Mode mode, bool readOnly)
        {
            var connection = new ConnectionString { Filename = filename, ReadOnly = readOnly, Connection = ConnectionType.Shared };
            if (mode == Mode.TwoFileShared) connection.SharedOneFile = false;
            return connection;
        }
    }
}
