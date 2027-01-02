using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Engine
{
    // The rebuilt or restored engine takes the place of the closed one, or fails to.
    public partial class RebuildReopenState_Tests
    {
        /// <summary>The new engine cannot be handed over: it must not stay open behind the closed connection.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_engine_that_is_opened_but_not_handed_over_is_closed_again(bool fails)
        {
            using (var engine = new LiteEngine(new EngineSettings { Filename = Filename }))
            {
                engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
                if (fails) Directory.CreateDirectory(Obstacle);
                engine.BeforeStatePublished = () => throw new InvalidOperationException("injected publication");
                Action rebuild = () => engine.Rebuild();
                var error = rebuild.Should().Throw<Exception>().Which;
                if (!fails) error.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
                Action use = () => engine.GetCollectionNames();
                use.Should().Throw<LiteException>().WithMessage("*injected publication*");
                // On Windows the connection's own lock handle refuses this one until it is disposed.
                if (!WindowsFileRelease.IsWindows) using (Handle(Filename)) { }
            }
            using (Handle(Filename)) { }
            if (fails) Directory.Delete(Obstacle);
            AssertCold(null, 1);
        }

        /// <summary>The recovery marker stays, so nobody opens the engine again: the call says that, not only that it is closed.</summary>
        [Theory]
        [InlineData("insert")]
        [InlineData("query")]
        [InlineData("begin")]
        [InlineData("handle")]
        [InlineData("commit")]
        [InlineData("checkpoint")]
        [InlineData("pragma")]
        public void A_call_that_slept_through_a_rebuild_that_could_not_reopen_says_why(string call)
        {
            using var engine = new LiteEngine(new EngineSettings { Filename = Filename });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var rows = db.GetCollection("rows");
            rows.Insert(Row(1));
            using var asleep = new ManualResetEventSlim();
            using var wake = new ManualResetEventSlim();
            Thread caller = null;
            Exception error = null;
            engine.AfterStateRead = () =>
            {
                if (Thread.CurrentThread != caller || asleep.IsSet) return;
                asleep.Set();
                wake.Wait(Limit);
            };
            caller = new Thread(() => error = Record.Exception(() =>
            {
                switch (call)
                {
                    case "insert": rows.Insert(Row(5)); break;
                    case "query": rows.FindAll().ToList(); break;
                    case "begin": db.BeginTrans(); break;
                    case "handle": db.BeginTransaction(); break;
                    case "commit": db.Commit(); break;
                    case "checkpoint": db.Checkpoint(); break;
                    case "pragma": db.UserVersion = 5; break;
                }
            })) { IsBackground = true };
            caller.Start();
            asleep.Wait(Limit).Should().BeTrue();
            RebuildService.SimulateInstallFailure = phase =>
            {
                if (phase == "after-temp-install" || phase == "before-recovery-marker-delete") throw new IOException("injected " + phase);
            };
            Record.Exception(() => db.Rebuild()).Should().BeOfType<IOException>();
            RebuildService.SimulateInstallFailure = null;
            wake.Set();
            caller.Join(Limit).Should().BeTrue();
            error.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.REBUILD_INCOMPLETE);
        }

        /// <summary>
        /// The caller's log stream disposes the connection while its own rebuild runs. The locks are gone then: an
        /// engine that stayed open would write beside the next owner of the file.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_dispose_inside_the_rebuild_leaves_no_open_engine(bool fails)
        {
            var log = new FailingLog();
            var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            if (fails) Directory.CreateDirectory(Obstacle);
            log.Flushing = () => { log.Flushing = null; engine.Dispose(); };
            Record.Exception(() => engine.Rebuild()).Should().NotBeNull();
            log.Flushing.Should().BeNull();
            Action use = () => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32);
            use.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            using (Handle(Filename)) { }
        }

        /// <summary>The second rebuild passed its first checks and waits for the files while the first one ends the engine.</summary>
        [Theory]
        [InlineData(null)]
        [InlineData("en-GB/IgnoreCase")]
        public void A_waiting_rebuild_says_why_the_first_one_ended_the_engine(string collation)
        {
            using var db = Open(Direct);
            db.GetCollection("rows").Insert(Row(1));
            using var waits = new ManualResetEventSlim();
            using var ended = new ManualResetEventSlim();
            Exception second = null;
            Thread waiting = null;
            DirectProcessHost.BeforeMaintenance = _ =>
            {
                if (Thread.CurrentThread != waiting) return;
                waits.Set();
                ended.Wait(Limit);
            };
            waiting = new Thread(() => second = Record.Exception(() =>
                db.Rebuild(collation == null ? null : new RebuildOptions { Collation = new Collation(collation) }))) { IsBackground = true };
            waiting.Start();
            waits.Wait(Limit).Should().BeTrue();
            // Neither file can go back: nothing is left at the live path.
            Fail("after-temp-install", "before-candidate-republish", "before-log-rollback", "before-source-rollback", "before-recovery-marker-delete");
            Record.Exception(() => db.Rebuild()).Should().NotBeNull();
            RebuildService.SimulateInstallFailure = null;
            ended.Set();
            waiting.Join(Limit).Should().BeTrue();
            second.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.REBUILD_INCOMPLETE);
            second.Message.Should().Contain("injected after-temp-install");
        }

        /// <summary>The rebuild is done, but its result cannot be opened: the caller must learn that the password changed.</summary>
        [Theory]
        [InlineData(Direct)]
        [InlineData(Shared)]
        [OneFileData(SharedOneFile)]
        public void A_result_that_cannot_be_opened_is_reported_as_the_live_file(string mode)
        {
            var header = new byte[64];
            using (var db = Open(mode, "old"))
            {
                db.GetCollection("rows").Insert(Row(1));
                RebuildService.SimulateInstallFailure = phase => { if (phase == "after-temp-install") header = Overwrite(new byte[64]); };
                var error = Record.Exception(() => db.Rebuild(new RebuildOptions { Password = "new" }));
                RebuildService.SimulateInstallFailure = null;
                error.Should().NotBeNull();
                error.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
            }
#if NET8_0_OR_GREATER
            LiteDatabase.ReleaseAllIdle();
#endif
            Overwrite(header);
            AssertCold("new", 1);
        }

        [Fact]
        public void An_emptied_result_of_a_rebuild_is_not_replaced_by_a_new_database()
        {
            using (var db = Open(Direct))
            {
                db.GetCollection("rows").Insert(Row(1));
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase != "before-recovery-marker-delete") return;
                    using var file = new FileStream(Filename, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    file.SetLength(0);
                };
                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<Exception>();
                RebuildService.SimulateInstallFailure = null;
                Action use = () => db.GetCollection("rows").Count();
                use.Should().Throw<LiteException>().WithMessage("*was rebuilt*");
            }
            new FileInfo(Filename).Length.Should().Be(0);
        }

        /// <summary>A virus scanner has the new file open for a moment.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_reopen_waits_out_a_sharing_violation(bool fails)
        {
            var violations = 0;
            var settings = new EngineSettings { Filename = Filename };
            settings.OpenValidated = () =>
            {
                if (violations > 0 && violations-- > 0) throw new IOException("in use", unchecked((int)0x80070020));
            };
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.GetCollection("rows").Insert(Row(1));
                if (fails) Directory.CreateDirectory(Obstacle);
                violations = 2;
                (Record.Exception(() => db.Rebuild()) != null).Should().Be(fails);
                violations.Should().Be(0);
                if (fails) Directory.Delete(Obstacle);
                db.GetCollection("rows").Insert(Row(2));
                Ids(db).Should().Equal(1, 2);
            }
            AssertCold(null, 1, 2);
        }

        /// <summary>Shared mode opens its next engines with the same settings: they must be able to create a file again.</summary>
        [Fact]
        public void The_settings_only_refuse_to_create_a_file_during_the_reopen()
        {
            var settings = new EngineSettings { Filename = Filename, BypassDirectHost = true };
            var during = new List<bool>();
            settings.OpenValidated = () => during.Add(settings.ExistingFileOnly);
            using (var engine = new LiteEngine(settings))
            {
                engine.Rebuild();
                settings.ExistingFileOnly.Should().BeFalse();
                settings.OpenValidated = () => throw new InvalidOperationException("injected open");
                Action rebuild = () => engine.Rebuild();
                rebuild.Should().Throw<InvalidOperationException>();
                settings.ExistingFileOnly.Should().BeFalse();
            }
            during.Should().StartWith(false).And.EndWith(true);
        }

        [UnixFact] // Windows keeps a file that Direct has open.
        public void Without_native_admission_a_missing_file_still_refuses_the_rebuild()
        {
            using var storage = AdmissionTestHooks.UnsupportedVolume(DatabaseFileIdentity.CanonicalPath(Filename));
            using var db = new LiteDatabase(new ConnectionString { Filename = Filename, Admission = AdmissionMode.UnsafeSharedStorage });
            db.GetCollection("rows").Insert(Row(1));
            db.Checkpoint();
            File.Move(Filename, Filename + ".moved");
            Action rebuild = () => db.Rebuild();
            rebuild.Should().Throw<IOException>().WithMessage("*moved or deleted*");
            Ids(db).Should().Equal(1);
            File.Exists(Filename).Should().BeFalse();
        }
    }
}
