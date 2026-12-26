#if NET8_0_OR_GREATER
using System;
using System.IO;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Review of #3174, M2: after the last Dispose the program may replace the files, as with 5.0.21. On Unix .NET
    /// takes an advisory flock with every FileStream, so a read stream that an idle participant keeps refused
    /// File.Copy over the file and File.Create for the whole linger interval, in every .NET process. The idle
    /// participant now keeps its streams without that lock. Windows refuses the replacement itself (documented).
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerFileReplacement_Tests : SharedLingerDutyFixture
    {
        private string Template => Path.Combine(_directory, "template.db");

        private void SeedTemplate(string password)
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = Template, Password = password });
            db.GetCollection("docs").Insert(Row(7, "template"));
        }

        // Row 1 is committed and read, and the participant that keeps the snapshot of that read is idle.
        private SharedMemoryReaderTable Linger(bool readOnly = false, string password = null)
        {
            using (var seed = new LiteDatabase(Connection(0, password: password))) seed.GetCollection("docs").Insert(Row(1));
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Connection(Lingering, readOnly, password)))
            {
                for (var read = 0; read < 3; read++) Docs(db).Should().Contain("1=saved");
                table = Engine(db).MappedReaderTable;
            }
            table.Idle.Should().BeTrue();
            return table;
        }

        private static void OpenExclusively(string filename)
        {
            using var file = new FileStream(filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        [OneFileTheory]
        [InlineData(false, null)]
        [InlineData(true, null)]
        [InlineData(false, "secret")]
        [InlineData(true, "secret")]
        public void File_Copy_over_a_lingering_database_works_and_the_next_open_reads_the_copy(bool readOnly, string password)
        {
            if (DatabaseFileIdentity.Windows) return;
            this.SeedTemplate(password);
            this.Linger(readOnly, password);

            File.Copy(Template, Filename, overwrite: true);

            using var db = new LiteDatabase(Connection(Lingering, readOnly, password));
            Docs(db).Should().Equal("7=template");
        }

        [OneFileFact]
        public void File_Create_over_a_lingering_database_works_and_the_next_open_creates_a_new_one()
        {
            if (DatabaseFileIdentity.Windows) return;
            this.Linger();

            File.Create(Filename).Dispose();

            using var db = new LiteDatabase(Connection(Lingering));
            Docs(db).Should().BeEmpty();
            db.GetCollection("docs").Insert(Row(3));
            Docs(db).Should().Equal("3=saved");
        }

        // A connection with durable commits=false leaves its synced WAL to the end of the interval, so the
        // snapshot of its participant reads both files.
        [OneFileFact]
        public void Neither_file_is_locked_while_the_participant_lingers_next_to_its_wal()
        {
            if (DatabaseFileIdentity.Windows) return;
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var connection = Connection(Lingering);
            connection.DurableCommits = false;
            SharedMemoryReaderTable table;
            using (var reader = new LiteDatabase(connection))
            {
                using (var writer = new LiteDatabase(connection)) writer.GetCollection("docs").Insert(Row(2));
                for (var read = 0; read < 3; read++) Docs(reader).Should().Equal("1=saved", "2=saved");
                table = Engine(reader).MappedReaderTable;
            }
            table.Idle.Should().BeTrue();
            LogEmpty.Should().BeFalse("the opted-out commit is completed at the end of the interval");
            table.ReadCache.Snapshot.Should().NotBeNull("the last read left its snapshot to the interval");

            OpenExclusively(Filename);
            OpenExclusively(Log);

            using var db = new LiteDatabase(Connection(Lingering));
            Docs(db).Should().Equal("1=saved", "2=saved");
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_reused_snapshot_takes_its_lock_back_before_it_is_read(bool readOnly)
        {
            if (DatabaseFileIdentity.Windows) return;
            var table = this.Linger(readOnly);
            var snapshot = table.ReadCache.Snapshot?.Engine;
            if (snapshot != null) snapshot.ReadLocksReleased.Should().BeTrue();

            using (var db = new LiteDatabase(Connection(Lingering, readOnly)))
            {
                Engine(db).MappedReaderTable.Should().BeSameAs(table, "unchanged files: the participant is reused");
                Docs(db).Should().Equal("1=saved");
                if (snapshot != null) snapshot.ReadLocksReleased.Should().BeFalse();
                Action open = () => OpenExclusively(Filename);
                open.Should().Throw<IOException>("a database that is in use stays locked for .NET programs, as in 5.0.21");
            }
            OpenExclusively(Filename);
        }

        // The lock cannot come back while a program has the file open exclusively. The open then fails like the open
        // of a database that nobody lingers on, and a snapshot without its lock is not read later either.
        [OneFileFact]
        public void An_open_next_to_an_exclusive_stream_is_refused_and_works_afterwards()
        {
            if (DatabaseFileIdentity.Windows) return;
            this.Linger();
            using (new FileStream(Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Action open = () => { using var db = new LiteDatabase(Connection(Lingering)); Docs(db); };
                open.Should().Throw<IOException>();
            }
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                Docs(db).Should().Equal("1=saved");
                db.GetCollection("docs").Insert(Row(2));
                Docs(db).Should().Equal("1=saved", "2=saved");
            }
            this.DataFileAlone().Should().Equal("1=saved", "2=saved");
        }
    }
}
#endif
