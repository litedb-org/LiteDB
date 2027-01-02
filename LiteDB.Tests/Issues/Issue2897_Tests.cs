using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using FluentAssertions;
using LiteDB;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// #2897: Mono keeps an in-process share table (Windows FileShare semantics). A writable
    /// data-file stream opened with <see cref="FileShare.Read"/> blocks the next open with the
    /// same share mode until the previous handle leaves the table, even after Dispose. Shared
    /// mode on non-Windows volumes opened writers per operation with FileShare.Read, so a late
    /// handle from the previous operation intermittently failed EnsureIndex and other writes.
    /// </summary>
    public class Issue2897_Tests
    {
        private sealed class EncashmentRequest
        {
            public DateTime Time { get; set; }
            public bool Sent { get; set; }
        }

        [Fact]
        public void Shared_connection_without_handle_cache_uses_cooperative_writer_sharing()
        {
            using var file = new TempFile();
            var settings = new EngineSettings { Filename = file.Filename, SharedConnection = true };
            var factory = settings.CreateDataFactory().Should().BeOfType<FileStreamFactory>().Subject;
            factory.WriterFileShare.Should().Be(SharedFileHandles.Share);
            settings.CreateLogFactory().Should().BeOfType<FileStreamFactory>().Subject.WriterFileShare
                .Should().Be(SharedFileHandles.Share);
        }

        [Fact]
        public void Direct_connection_keeps_exclusive_writer_sharing()
        {
            using var file = new TempFile();
            var factory = new EngineSettings { Filename = file.Filename }.CreateDataFactory()
                .Should().BeOfType<FileStreamFactory>().Subject;
            factory.WriterFileShare.Should().Be(FileShare.Read);
        }

        [Fact]
        public void Shared_mode_survives_mono_style_late_writer_release_on_windows()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            using var file = new TempFile();
            var connection = new ConnectionString
            {
                Filename = file.Filename,
                Connection = ConnectionType.Shared
            };
            using (var db = new LiteDatabase(connection))
            {
                var col = db.GetCollection<EncashmentRequest>("encashments");
                col.EnsureIndex(x => x.Time);
                col.Insert(new EncashmentRequest { Time = DateTime.UtcNow, Sent = false });
            }

            // Mono (and Windows) still list a disposed engine's writer while FileShare.Read blocks another Read-share writer.
            using var staleData = new FileStream(file.Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            using (var db = new LiteDatabase(connection))
            {
                var col = db.GetCollection<EncashmentRequest>("encashments");
                col.EnsureIndex(x => x.Time);
                col.Find(x => x.Sent == false).ToList().Should().ContainSingle();
            }
        }

        [Fact]
        public void Locked_repeated_shared_open_dispose_under_contention_does_not_throw()
        {
            using var file = new TempFile();
            var connection = new ConnectionString
            {
                Filename = file.Filename,
                Connection = ConnectionType.Shared
            };
            var gate = new object();
            const int threads = 8;
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            var workers = Enumerable.Range(0, threads)
                .Select(_ => new Thread(() =>
                {
                    try
                    {
                        for (var i = 0; i < 50; i++)
                        {
                            lock (gate)
                            {
                                using var db = new LiteDatabase(connection);
                                var col = db.GetCollection<EncashmentRequest>("encashments");
                                col.EnsureIndex(x => x.Time);
                                if (i % 3 == 0)
                                    col.Insert(new EncashmentRequest { Time = DateTime.UtcNow, Sent = false });
                                col.Find(x => x.Sent == false).ToList();
                            }
                        }
                    }
                    catch (Exception error) { errors.Enqueue(error); }
                }))
                .ToList();

            workers.ForEach(worker => worker.Start());
            workers.ForEach(worker => worker.Join(TimeSpan.FromSeconds(30)).Should().BeTrue());
            errors.Should().BeEmpty();
        }
    }
}