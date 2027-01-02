#if !NETFRAMEWORK
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A Direct host runs only on an admission of its own strength, confirmed under the registry gate: a writer
    /// excludes every other process, a reader only writers. The open takes its admission before that gate, so the
    /// host it found can close, or fail, in between.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class DirectHostAdmissionStrength_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-strength-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        public DirectHostAdmissionStrength_Tests() => Directory.CreateDirectory(_directory);
        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);

        private ConnectionString Connection(bool readOnly, string password = null) =>
            new ConnectionString { Filename = Filename, Password = password, ReadOnly = readOnly };

        private void Seed(string password = null)
        {
            using var db = new LiteDatabase(Connection(false, password));
            db.GetCollection("docs").Insert(Enumerable.Range(0, 10).Select(id => new BsonDocument { ["_id"] = id }));
        }

        // Two processes read the file, and each closes its last read-only database while another of its threads opens
        // the file for writing. Both writers used to run on the shared lock of the read-only databases, and
        // overwrote each other's acknowledged commits.
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Two_processes_that_switch_from_reading_to_writing_never_both_write(string password)
        {
            this.Seed(password);
            using (var child = new MvccProcess("direct-host-handoff", Filename, password))
            {
                await child.Expect("reading 10");
                var reader = new LiteDatabase(Connection(true, password));
                Action switchOver = () => DirectHandoff.Open(Connection(false, password), reader.Dispose).Dispose();
                switchOver.Should().Throw<IOException>("the other process still reads the file").WithMessage("*another process holds*");

                child.Send("write");
                await child.Expect("writing");
                foreach (var readOnly in new[] { true, false })
                {
                    Action open = () => new LiteDatabase(Connection(readOnly, password)).Dispose();
                    open.Should().Throw<IOException>("the other process writes the file").WithMessage("*another process holds*");
                }
                child.Send("insert");
                await child.Expect("acknowledged 50");
                child.Send("close");
                await child.Expect("done");
                await child.Finish();
            }

            var last = new LiteDatabase(Connection(true, password));
            using (var writer = DirectHandoff.Open(Connection(false, password), last.Dispose))
            {
                await MvccProcess.Run("direct-host-readonly-refused", Filename, password);
                await MvccProcess.Run("direct-host-direct-refused", Filename, password);
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2000 });
            }
            using var cold = new LiteDatabase(Connection(false, password));
            cold.GetCollection("docs").FindAll().Select(doc => doc["_id"].AsInt32).Should()
                .Equal(Enumerable.Range(0, 10).Concat(Enumerable.Range(1000, 50)).Append(2000));
        }

        [Fact]
        public async Task A_reader_that_meets_a_closing_writer_admits_readers_of_other_processes()
        {
            this.Seed();
            var writer = new LiteDatabase(Connection(false));
            using var reader = DirectHandoff.Open(Connection(true), writer.Dispose);
            await MvccProcess.Run("direct-host-readonly-open", Filename, null);
            await MvccProcess.Run("direct-host-direct-refused", Filename, null);
            reader.GetCollection("docs").Count().Should().Be(10);
        }

        // The entry of a failed replacement can hold the lock of a file that is no longer at the path.
        [Fact]
        public async Task An_open_that_meets_a_failed_replacement_takes_a_new_admission()
        {
            this.Seed();
            var canonical = DatabaseFileIdentity.CanonicalPath(Filename);
            var failing = new LiteDatabase(Connection(false));
            using var writer = DirectHandoff.Open(Connection(false), () =>
            {
                NativeAdmission.ReplacementStage = (path, stage) =>
                {
                    if (path == canonical && stage == "old-identity-removed") throw new IOException("rekey failure");
                };
                try
                {
                    Action rebuild = () => failing.Rebuild();
                    rebuild.Should().Throw<IOException>().WithMessage("rekey failure");
                }
                finally { NativeAdmission.ReplacementStage = null; }
                failing.Dispose();
                // Only locks that something still owns may refuse the other processes below.
                GC.Collect();
                GC.WaitForPendingFinalizers();
            });
            await MvccProcess.Run("direct-host-readonly-refused", Filename, null);
            await MvccProcess.Run("direct-host-direct-refused", Filename, null);
            writer.GetCollection("docs").Count().Should().Be(10);
        }

        // A read-only open repairs a damaged file (AutoRebuild) under an exclusive lock, and reads it afterwards.
        [Fact]
        public async Task A_read_only_open_that_rebuilt_the_file_admits_other_readers_and_no_writer()
        {
            this.Seed();
            var bytes = File.ReadAllBytes(Filename);
            bytes[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            PageChecksum.Write(new BufferSlice(bytes, 0, Constants.PAGE_SIZE));
            File.WriteAllBytes(Filename, bytes);
            var settings = Connection(true);
            settings.AutoRebuild = true;
            using var reader = new LiteDatabase(settings);
            Directory.GetFiles(_directory, "*backup*").Should().NotBeEmpty();
            await MvccProcess.Run("direct-host-readonly-open", Filename, null);
            await MvccProcess.Run("direct-host-direct-refused", Filename, null);
            await MvccProcess.Run("direct-host-shared-refused", Filename, null);
            reader.GetCollection("docs").Count().Should().Be(10);
        }

        // Something else replaces the rebuilt file before its lock is registered: this process holds no lock on it.
        [Fact]
        public void A_file_swapped_under_a_rebuild_stops_the_database_until_it_is_opened_again()
        {
            if (WindowsFileRelease.IsWindows) return; // the open handles keep the name
            this.Seed();
            var canonical = DatabaseFileIdentity.CanonicalPath(Filename);
            using (var db = new LiteDatabase(Connection(false)))
            {
                RebuildService.SimulateInstallFailure = stage =>
                {
                    if (stage != "after-temp-install") return;
                    File.Copy(canonical, canonical + ".copy");
                    File.Move(canonical + ".copy", canonical, true);
                };
                try
                {
                    Action rebuild = () => db.Rebuild();
                    rebuild.Should().Throw<IOException>().WithMessage("*changed while it was installed*");
                }
                finally { RebuildService.SimulateInstallFailure = null; }
                Action use = () => db.GetCollection("docs").Count();
                use.Should().Throw<Exception>();
            }
            using var cold = new LiteDatabase(Connection(false));
            cold.GetCollection("docs").Count().Should().Be(10);
        }
    }
}
#endif
