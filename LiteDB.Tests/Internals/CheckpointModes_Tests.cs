using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Internals
{
    /// <summary>Settings, sync counts and header state of checkpoint modes (docs/checkpoint-modes.md).</summary>
    public class CheckpointModes_Tests
    {
        [Theory]
        [InlineData(4, 2, 2)]
        [InlineData(2, 1, 1)]
        [InlineData(1, 0, 1)]
        public void FullCheckpoint_IssuesTheConfiguredDeviceSyncs(int mode, int logSyncs, int dataSyncs)
        {
            foreach (var durable in new[] { true, false })
            foreach (var password in new[] { null, "secret" })
            {
                using var scenario = new CheckpointModeScenario(mode, password, durable);
                var log = scenario.Log.Syncs;
                var data = scenario.Data.Syncs;
                scenario.Db.Checkpoint();
                (scenario.Log.Syncs - log).Should().Be(logSyncs, $"mode {mode}, durable {durable}, password {password}: WAL syncs");
                (scenario.Data.Syncs - data).Should().Be(dataSyncs, $"mode {mode}: data syncs");
                scenario.Db.GetCollection("$database").FindAll().Single()["logFileSize"].AsInt32.Should().Be(0);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Mode4_KeepsTheRedoBytesZero_Mode2_PublishesSuccessorSaltAndSequence(string password)
        {
            using var data = new MemoryStream();
            using var log = new MemoryStream();
            using (var db = new LiteDatabase(new LiteEngine(CheckpointModeScenario.Settings(data, log, password, 4)), disposeOnClose: true) { CheckpointSize = 0 })
            {
                db.GetCollection("a").Insert(CheckpointModeScenario.Docs(1));
                var before = Header(data, password);
                db.Checkpoint();
                var after = Header(data, password);
                WalGeneration.RedoSequence(new BufferSlice(after, 0, PAGE_SIZE)).Should().Be(0u);
                WalGeneration.HeaderSalt(new BufferSlice(after, 0, PAGE_SIZE)).Should()
                    .NotEqual(WalGeneration.Successor(WalGeneration.HeaderSalt(new BufferSlice(before, 0, PAGE_SIZE))), "mode 4 draws a random salt");
            }
            data.Position = log.Position = 0;
            using (var db = new LiteDatabase(new LiteEngine(CheckpointModeScenario.Settings(data, log, password, 2)), disposeOnClose: true) { CheckpointSize = 0 })
            {
                var before = WalGeneration.HeaderSalt(new BufferSlice(Header(data, password), 0, PAGE_SIZE));
                db.GetCollection("a").Insert(CheckpointModeScenario.Doc(100, 1));
                db.GetCollection("a").Insert(CheckpointModeScenario.Doc(101, 1));
                db.Checkpoint();
                var after = new BufferSlice(Header(data, password), 0, PAGE_SIZE);
                WalGeneration.HeaderSalt(after).Should().Equal(WalGeneration.Successor(before));
                WalGeneration.RedoSequence(after).Should().Be(2u, "two commits in the copied chain");
            }
            // The default engine recovers and continues the file.
            data.Position = log.Position = 0;
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log, Password = password })))
                db.GetCollection("a").Count().Should().Be(8);
        }

        private static byte[] Header(Stream data, string password)
        {
            using var factory = new StreamFactory(data, password);
            using var stream = factory.GetStream(true, false);
            var page = new byte[PAGE_SIZE];
            stream.Position = 0;
            stream.ReadRequired(page, 0, page.Length);
            return page;
        }

        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void PeerPublishedTheSuccessorWithoutAReset_NextCheckpointUsesFourSyncs(string password)
        {
            // A Shared peer's full two-sync checkpoint whose WAL reset was refused leaves the WAL
            // chain G next to a header that already names succ(G). An engine opened before that
            // must not stamp its stale salt into a two-sync copy (docs/checkpoint-modes.md).
            using var scenario = new CheckpointModeScenario(2, password);
            using (var factory = new StreamFactory(scenario.Data, password))
            using (var stream = factory.GetStream(true, false))
            {
                var page = new byte[PAGE_SIZE];
                stream.Position = 0;
                stream.ReadRequired(page, 0, page.Length);
                var header = new BufferSlice(page, 0, PAGE_SIZE);
                var next = WalGeneration.Successor(WalGeneration.HeaderSalt(header));
                Buffer.BlockCopy(next, 0, page, WalChecksum.SaltPosition, 16);
                header.Write(7u, WalGeneration.RedoSequencePosition);
                PageChecksum.Write(header);
                stream.Position = 0;
                stream.Write(page, 0, page.Length);
                stream.FlushToDisk();
            }
            var log = scenario.Log.Syncs;
            scenario.Db.Checkpoint();
            (scenario.Log.Syncs - log).Should().Be(2, "a replayed previous chain is checkpointed with four syncs");
            scenario.Db.Dispose();
            scenario.Db = null;
            scenario.Engine.Dispose();
            scenario.Engine = null;
            CheckpointModeScenario.AssertRecovered(scenario.Data.ToArray(), scenario.Log.ToArray(), password, 2, "after peer publication");
        }

        [Fact]
        public void Settings_DefaultIs4_ParseRenderAndRefuseOtherValues()
        {
            new EngineSettings().CheckpointSyncs.Should().Be(4);
            new ConnectionString("Filename=x.db").CheckpointSyncs.Should().Be(4);
            var two = new ConnectionString("Filename=x.db;Checkpoint Syncs=2;Checkpoint Syncs Experimental=true");
            two.CheckpointSyncs.Should().Be(2);
            two.CheckpointSyncsExperimental.Should().BeTrue();
            two.ToString().Should().Contain("Checkpoint Syncs=2").And.Contain("Checkpoint Syncs Experimental=true");
            new ConnectionString("Filename=x.db").ToString().Should().NotContain("Checkpoint Syncs");
            new ConnectionString(two.ToString()).CheckpointSyncs.Should().Be(2);
            foreach (var bad in new[] { "0", "3", "5", "-1" })
            {
                Action parse = () => new ConnectionString("Filename=x.db;Checkpoint Syncs Experimental=true;Checkpoint Syncs=" + bad);
                parse.Should().Throw<ArgumentException>();
            }
            Action open = () => new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream(), CheckpointSyncs = 3 });
            open.Should().Throw<ArgumentOutOfRangeException>();
        }

        [Theory]
        [InlineData(4, true)]
        [InlineData(2, true)]
        [InlineData(1, false)]
        public void Database_ReportsModeAndPowerLossSafety(int mode, bool safe)
        {
            using var db = new LiteDatabase(new LiteEngine(CheckpointModeScenario.Settings(new MemoryStream(), new MemoryStream(), null, mode)));
            var info = db.GetCollection("$database").FindAll().Single();
            info["checkpointSyncs"].AsInt32.Should().Be(mode);
            info["checkpointPowerLossSafe"].AsBoolean.Should().Be(safe);
        }

        [Fact]
        public void Shared_RefusesMode1_AcceptsMode2()
        {
            using var file = new TempFile();
            Action shared1 = () => new LiteDatabase($"Filename={file.Filename};Connection=Shared;Checkpoint Syncs=1;Checkpoint Syncs Experimental=true");
            shared1.Should().Throw<NotSupportedException>().WithMessage("*Shared*");
            File.Exists(file.Filename).Should().BeFalse("the refusal happens before the file is created");
            using (var db = new LiteDatabase($"Filename={file.Filename};Connection=Shared;Checkpoint Syncs=2;Checkpoint Syncs Experimental=true"))
            {
                db.GetCollection("a").Insert(CheckpointModeScenario.Docs(1));
                db.Checkpoint();
            }
            using (var db = new LiteDatabase($"Filename={file.Filename};Connection=Shared"))
                db.GetCollection("a").Count().Should().Be(6);
        }

        [Theory]
        [InlineData(2)]
        [InlineData(1)]
        public void FileBacked_CheckpointCloseAndReopen_InEveryMode(int mode)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase($"Filename={file.Filename};Checkpoint Syncs={mode};Checkpoint Syncs Experimental=true"))
            {
                db.CheckpointSize = 0;
                db.GetCollection("a").Insert(CheckpointModeScenario.Docs(1));
                db.Checkpoint();
                db.GetCollection("a").Update(CheckpointModeScenario.Docs(2));
            }
            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("a").FindAll().Select(d => d["value"].AsInt32).Should().OnlyContain(v => v == 2);
                db.GetCollection("a").Count().Should().Be(6);
            }
        }

        [Fact]
        public void Direct_SameFileWithAnotherMode_IsIncompatible()
        {
            using var file = new TempFile();
            using var first = new LiteDatabase($"Filename={file.Filename};Connection=Direct");
            first.GetCollection("a").Insert(CheckpointModeScenario.Doc(1, 1));
            Action second = () => new LiteDatabase($"Filename={file.Filename};Connection=Direct;Checkpoint Syncs=2;Checkpoint Syncs Experimental=true").GetCollection("a").Count();
            second.Should().Throw<InvalidOperationException>().WithMessage("*Incompatible*");
        }

        [Fact]
        public void Salt_SuccessorAndPredecessorAreInverseAndCarry()
        {
            var salt = Enumerable.Repeat((byte)0xFF, 8).Concat(Enumerable.Range(1, 8).Select(i => (byte)i)).ToArray();
            var next = WalGeneration.Successor(salt);
            next.Take(8).Should().OnlyContain(b => b == 0, "the counter wraps");
            next.Skip(8).Should().Equal(salt.Skip(8), "the random half is kept");
            WalGeneration.Predecessor(next).Should().Equal(salt);
            WalGeneration.Successor(WalGeneration.Successor(salt)).Should().NotEqual(salt);
        }

        [Fact]
        public void ShareGeneration_IsSaltEqualityWithoutRedoSequence()
        {
            byte[] Page(byte[] salt, uint sequence)
            {
                var page = new byte[PAGE_SIZE];
                Buffer.BlockCopy(salt, 0, page, WalChecksum.SaltPosition, 16);
                new BufferSlice(page, 0, PAGE_SIZE).Write(sequence, WalGeneration.RedoSequencePosition);
                return page;
            }
            var g = Guid.NewGuid().ToByteArray();
            var other = Guid.NewGuid().ToByteArray();
            WalGeneration.ShareGeneration(Page(g, 0), Page(g, 0)).Should().BeTrue();
            WalGeneration.ShareGeneration(Page(g, 0), Page(other, 0)).Should().BeFalse("the four-sync rule is unchanged");
            WalGeneration.ShareGeneration(Page(WalGeneration.Successor(g), 5), Page(g, 0)).Should().BeTrue("the copy header still accepts G");
            WalGeneration.ShareGeneration(Page(WalGeneration.Successor(g), 0), Page(g, 0)).Should().BeFalse();
            WalGeneration.ShareGeneration(Page(other, 0), Page(WalGeneration.Successor(g), 5)).Should().BeFalse();
        }

        [Fact]
        public void RedoSequenceWithRetirementRoot_FailsClosed()
        {
            var page = new byte[PAGE_SIZE];
            var header = new BufferSlice(page, 0, PAGE_SIZE);
            page[HeaderPage.P_FILE_VERSION] = HeaderPage.MVCC_FILE_VERSION;
            header.Write(3u, WalGeneration.RedoSequencePosition);
            header.Write((long)PAGE_SIZE, WalRetirement.RootPosition);
            Action select = () => WalGeneration.Select(header, null, 0);
            select.Should().Throw<PageChecksumException>();
            header.Write(0L, WalRetirement.RootPosition);
            WalGeneration.Select(header, null, 0).Should().Equal(WalGeneration.HeaderSalt(header));
        }
    }
}
