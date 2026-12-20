#if !NETFRAMEWORK
using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    // AS2-XPROC-1: read-only Direct processes share native admission (D-24). A read-only
    // AutoRebuild in another process must not replace the file under a live reader, which
    // would keep serving the old inode while later openers see the rebuilt one.
    public class DirectReadOnlyReplacement_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-ro-replace-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        public DirectReadOnlyReplacement_Tests() => Directory.CreateDirectory(_directory);

        [Fact]
        public async Task Read_only_AutoRebuild_refuses_replacement_under_another_process_read_only_reader()
        {
            using (var db = new LiteDatabase(Filename))
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "committed" });
            var bytes = File.ReadAllBytes(Filename);
            bytes[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            PageChecksum.Write(new BufferSlice(bytes, 0, Constants.PAGE_SIZE));
            File.WriteAllBytes(Filename, bytes);
            var settings = new ConnectionString { Filename = Filename, ReadOnly = true, AutoRebuild = true };

            using (var reader = new MvccProcess("direct-host-readonly-hold", Filename, null))
            {
                await reader.Expect("ready 1");
                Action rebuild = () => { using var db = new LiteDatabase(settings); };
                rebuild.Should().Throw<IOException>().WithMessage("*replacement requires all other processes closed*");
                File.ReadAllBytes(Filename).Should().Equal(bytes, "a refused replacement must leave the original file untouched");
                Directory.GetFiles(_directory, "*backup*").Should().BeEmpty();
                reader.Send("continue");
                await reader.Expect("after 1");
                await reader.Expect("done");
                await reader.Finish();
            }

            // Once the reader is gone the same open rebuilds as before.
            using (var db = new LiteDatabase(settings))
                db.GetCollection("docs").FindById(1)["value"].AsString.Should().Be("committed");
            Directory.GetFiles(_directory, "*backup*").Should().NotBeEmpty();
        }

        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);
    }
}
#endif
