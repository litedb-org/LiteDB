#if DEBUG || TESTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A checkpoint with two syncs writes the header for the next log before the pages it copies are safe. After a power
    /// loss the log of the previous header holds the only copy of the commits, for a rebuild as for an open.
    /// </summary>
    public class RebuildPreviousLog_Tests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void A_rebuild_reads_the_log_that_an_interrupted_checkpoint_copied(string password)
        {
            using var file = new TempFile();
            var logName = FileHelper.GetLogFile(file.Filename);
            var settings = new EngineSettings { Filename = file.Filename, Password = password, CheckpointSyncs = 2, CheckpointSyncsExperimental = true };
            byte[] before, after = null, log = null;
            settings.CheckpointStage = stage =>
            {
                if (stage != "data-flushed" || after != null) return;
                after = TempFile.ReadAllBytesShared(file.Filename);
                log = TempFile.ReadAllBytesShared(logName);
            };
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Enumerable.Range(1, 64).Select(x => new BsonDocument { ["_id"] = x, ["v"] = 0 }));
                db.Checkpoint();
                before = TempFile.ReadAllBytesShared(file.Filename);
                after = null;
                db.GetCollection("rows").Update(Enumerable.Range(1, 64).Select(x => new BsonDocument { ["_id"] = x, ["v"] = 1 }));
                db.Checkpoint();
            }
            after.Should().NotBeNull();

            // Only the header reached the disk. The pages of an encrypted file follow its salt page.
            var headers = password == null ? PAGE_SIZE : 2 * PAGE_SIZE;
            File.WriteAllBytes(file.Filename, after.Take(headers).Concat(before.Skip(headers)).ToArray());
            File.WriteAllBytes(logName, log);

            var errors = new List<FileReaderError>();
            using var reader = new FileReaderV8(new EngineSettings { Filename = file.Filename, Password = password }, errors);
            reader.Open();
            reader.GetDocuments("rows").Select(x => x["v"].AsInt32).Should().HaveCount(64).And.OnlyContain(x => x == 1);
        }
    }
}
#endif
