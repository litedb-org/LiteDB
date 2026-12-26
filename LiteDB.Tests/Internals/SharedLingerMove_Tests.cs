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
    /// Review of #3174, M1: after the last Dispose a database may be moved and opened under its new name at once, as
    /// with 5.0.21 (write to a temporary file, rename it over the old one). Native admission is keyed by the file, so
    /// the open met this process's own idle participant, which still has the previous path. Windows refuses the move
    /// itself while the participant lingers (documented).
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerMove_Tests : SharedLingerDutyFixture
    {
        private string Moved => Path.Combine(_directory, "moved.db");

        private static ConnectionString Next(string filename, ConnectionType type, int linger = Lingering) =>
            new ConnectionString { Filename = filename, Connection = type, SharedLinger = linger };

        private void Save(string filename, int id)
        {
            using var db = new LiteDatabase(Next(filename, ConnectionType.Shared));
            db.GetCollection("docs").Upsert(Row(id));
        }

        private static string[] Read(string filename, ConnectionType type)
        {
            using var db = new LiteDatabase(Next(filename, type));
            return Docs(db);
        }

        [OneFileTheory]
        [InlineData(ConnectionType.Shared)]
        [InlineData(ConnectionType.Direct)]
        public void Renamed_after_the_last_dispose_opens_under_its_new_name(ConnectionType next)
        {
            if (DatabaseFileIdentity.Windows) return;
            this.Save(Filename, 1);
            File.Move(Filename, Moved);
            Read(Moved, next).Should().Equal("1=saved");
        }

        [OneFileFact]
        public void In_a_moved_directory_it_opens_at_its_new_path()
        {
            if (DatabaseFileIdentity.Windows) return;
            var before = Path.Combine(_directory, "before");
            Directory.CreateDirectory(before);
            this.Save(Path.Combine(before, "test.db"), 1);
            var after = Path.Combine(_directory, "after");
            Directory.Move(before, after);
            Read(Path.Combine(after, "test.db"), ConnectionType.Direct).Should().Equal("1=saved");
        }

        // The usual safe save, several times in a row: each round moves a lingering file over a lingering file.
        [OneFileTheory]
        [InlineData(ConnectionType.Shared)]
        [InlineData(ConnectionType.Direct)]
        public void Written_to_a_temporary_file_and_renamed_over_the_old_one(ConnectionType next)
        {
            if (DatabaseFileIdentity.Windows) return;
            for (var round = 1; round <= 3; round++)
            {
                this.Save(Moved, round);
                File.Move(Moved, Filename, overwrite: true);
                Read(Filename, next).Should().Equal(round + "=saved");
            }
        }

        [OneFileTheory]
        [InlineData(ConnectionType.Shared)]
        [InlineData(ConnectionType.Direct)]
        public void A_database_in_use_is_still_refused_under_another_name(ConnectionType next)
        {
            if (DatabaseFileIdentity.Windows) return;
            using (var db = new LiteDatabase(Next(Filename, ConnectionType.Shared)))
            {
                db.GetCollection("docs").Insert(Row(1));
                File.Move(Filename, Moved);
                Action open = () => Read(Moved, next);
                open.Should().Throw<IOException>().WithMessage("*under another path*");
                File.Move(Moved, Filename);
                Docs(db).Should().Equal("1=saved");
            }
            Read(Filename, next).Should().Equal("1=saved");
        }

        // Nothing at the new name leads to another process, so an open there cannot ask it to leave: the refusal
        // names what the other process can do.
        [OneFileTheory]
        [InlineData(ConnectionType.Shared)]
        [InlineData(ConnectionType.Direct)]
        public void Lingering_in_another_process_the_refusal_names_the_way_out(ConnectionType next)
        {
            if (DatabaseFileIdentity.Windows) return;
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("write:1");
            peer.Do("close");
            File.Move(Filename, Moved);

            Action open = () => Read(Moved, next);
            open.Should().Throw<IOException>().WithMessage("*ReleaseAllIdle()*shared linger=0*");

            peer.Do("release");
            Read(Moved, next).Should().Equal("1=peer");
        }
    }
}
#endif
