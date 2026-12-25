using System;
using System.IO;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Open/close cost shortcuts (open-cheap). Each test pins the work a shortcut removes
    /// and the safety behavior it must keep.
    /// </summary>
    public class OpenCost_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-open-cost-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "data.db");

        public OpenCost_Tests() => Directory.CreateDirectory(_directory);

#if !NETFRAMEWORK
        [Fact]
        public void Windows_volume_qualification_inspects_the_admitted_handle_without_path_buffers()
        {
            if (!DatabaseFileIdentity.Windows) return;
            using (var db = new LiteDatabase(Filename)) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            var canonical = DatabaseFileIdentity.CanonicalPath(Filename);
            using var handle = DatabaseFileIdentity.Open(canonical, true, false);
            DatabaseVolumePolicy.IsNative(handle, canonical, allowFallback: false).Should().BeTrue();
            // A path walk with GetVolumePathNameW allocated a 64 KiB buffer per open.
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 20; i++) DatabaseVolumePolicy.IsNative(handle, canonical, allowFallback: false).Should().BeTrue();
            (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(256 * 1024);
        }
#endif

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Writer_opens_mark_only_new_hidden_files(bool hidden)
        {
            // The writer's existence probe only decides the hidden attribute of a new file.
            var marked = 0;
            var created = Path.Combine(_directory, "created.tmp");
            var existing = Path.Combine(_directory, "existing.tmp");
            File.WriteAllBytes(existing, new byte[1]);
            foreach (var name in new[] { created, existing })
            {
                var factory = new FileStreamFactory(name, null, false, hidden, setHiddenAttribute: path =>
                {
                    path.Should().Be(created);
                    marked++;
                });
                using (var stream = factory.GetStream(true, false)) stream.CanWrite.Should().BeTrue();
                File.Exists(name).Should().BeTrue();
            }
            marked.Should().Be(hidden ? 1 : 0);
            new FileInfo(existing).Length.Should().Be(1, "opening an existing file never truncates it");
        }

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
