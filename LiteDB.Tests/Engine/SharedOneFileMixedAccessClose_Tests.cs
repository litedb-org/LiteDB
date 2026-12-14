#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// With the default protocol a read-only and a writable facade share one participant. The
    /// participant's settings are captured from whichever facade opened it first, but access is per
    /// facade: when the last facade leaves, the final close must complete the writable facade's
    /// acknowledged commits in the data file even if a read-only facade opened the participant.
    /// Otherwise the commits stay only in the WAL, and a copy of just the data file loses them.
    /// </summary>
    public class SharedOneFileMixedAccessClose_Tests
    {
        // linger: 0 is the synchronous final close; null is the default (linger on since design v2.3 S8),
        // where the writable facade's idle step completes the data file before the participant lingers.
        [OneFileTheory]
        [InlineData(true, true, 0)]
        [InlineData(true, false, 0)]
        [InlineData(false, true, 0)]
        [InlineData(false, false, 0)]
        [InlineData(true, true, null)]
        [InlineData(true, false, null)]
        [InlineData(false, true, null)]
        [InlineData(false, false, null)]
        public void Last_dispose_leaves_the_writable_facades_commits_in_the_data_file(bool readerFirst, bool writerLast, int? linger)
        {
            var directory = Path.Combine(SharedMappedDirectory.Root, "shared-mixed-close-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var filename = Path.Combine(directory, "test.db");
                using (var seed = new LiteDatabase(new ConnectionString { Filename = filename, Connection = ConnectionType.Direct }))
                    seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });

                // Default protocol: no SharedOneFile override, so read-only and writable facades share one table.
                SharedEngine reader = null, writer = null;
                try
                {
                    if (readerFirst) reader = Open(filename, readOnly: true, linger);
                    writer = Open(filename, readOnly: false, linger);
                    if (!readerFirst) reader = Open(filename, readOnly: true, linger);
                    // The first facade opens the participant; the other adopts it.
                    var first = readerFirst ? reader : writer;
                    first.Pragma(Pragmas.CHECKPOINT);
                    var table = first.MappedReaderTable;
                    table.Should().NotBeNull("the default protocol must select the mapped participant here");
                    table.Settings.ReadOnly.Should().Be(readerFirst, "the participant captures the first facade's access");

                    writer.Insert("docs", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32).Should().Be(1);
                    ReferenceEquals(writer.MappedReaderTable, table).Should().BeTrue("both facades share the participant");
                    ReferenceEquals(reader.MappedReaderTable, table).Should().BeTrue("both facades share the participant");
                    writer.Pragma(Pragmas.CHECKPOINT).AsInt32.Should().BeGreaterThan(0, "the commit stays in the WAL until a checkpoint");
                    var pin = writer.Pin;
                    pin.Should().NotBeNull("the write leaves the writer tenure in place");

                    // The reader takes main, so the writer's tenure ends without a checkpoint: the
                    // writer keeps no core, and only the final close can complete the data file.
                    reader.Pragma(Pragmas.CHECKPOINT);
                    pin.WaitEnded(TimeSpan.FromSeconds(30)).Should().BeTrue("the reader's request ends the writer's tenure");
                    pin.WaitReleased();
                    writer.Pin.Should().BeNull();
                    new FileInfo(FileHelper.GetLogFile(filename)).Length.Should().BeGreaterThan(0, "the acknowledged commit is still only in the WAL");

                    (writerLast ? reader : writer).Dispose();
                    (writerLast ? writer : reader).Dispose();
                }
                finally
                {
                    reader?.Dispose();
                    writer?.Dispose();
                }

                // What a caller may rely on once the last Dispose returned: the data file alone is complete.
                var copy = Path.Combine(directory, "copy");
                Directory.CreateDirectory(copy);
                File.Copy(filename, Path.Combine(copy, "test.db"));
                using (var alone = new LiteDatabase(new ConnectionString { Filename = Path.Combine(copy, "test.db"), Connection = ConnectionType.Direct, ReadOnly = true }))
                    alone.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2 },
                        "the last Dispose of a participant a writable facade used completes its commits in the data file");
            }
            finally { WindowsFileRelease.DeleteDirectory(directory); }
        }

        private static SharedEngine Open(string filename, bool readOnly, int? linger)
        {
            var settings = new EngineSettings { Filename = filename, ReadOnly = readOnly };
            if (linger.HasValue) settings.SharedLinger = linger.Value;
            return new SharedEngine(settings);
        }
    }
}
#endif
