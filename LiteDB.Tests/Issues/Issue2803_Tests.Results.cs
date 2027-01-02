using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>What the failed end of a Shared result, transaction or call reports, and when it is only attached.</summary>
    public partial class Issue2803_Tests
    {
        /// <summary>A bad row ends the reading but not the engine, and then the end of the result fails.</summary>
        [Theory]
        [SharedLayouts]
        public void Failed_end_of_a_result_does_not_hide_a_bad_row(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var first = new FormatException("the transform failed");
            var release = new IOException("injected release failure");
            var settings = Sharing(file, oneFile);
            settings.ReadTransform = (collection, value) => collection == "large" && value["_id"] == 200 ? throw first : value;
            using var engine = new SharedEngine(settings);

            var failure = Record.Exception(() =>
            {
                using var reader = engine.Query("large", new Query { ForUpdate = true });
                engine.OwnershipStage = stage => { if (stage == "result-reconciled") throw release; };
                while (reader.Read()) { }
            });
            engine.OwnershipStage = null;

            failure.Should().BeSameAs(first);
            Attached(failure, release, ReleaseKey);
        }

        /// <summary>
        /// A statement in a loop over a result fails, but the engine goes on: the end of the loop does not replace that
        /// error, also when the caller rolled back first. After another success, or on another thread, its error is news.
        /// </summary>
        [Theory]
        [SharedLayouts("throw")]
        [SharedLayouts("rollback")]
        [SharedLayouts("went-on")]
        [SharedLayouts("read-on")]
        [SharedLayouts("other-thread")]
        public void Failed_end_of_a_result_is_attached_only_to_an_error_on_its_way(string then, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected release failure");
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                Exception inner = null, ended = null;
                var reader = engine.Query("large", new Query { ForUpdate = true });
                reader.Read().Should().BeTrue();
                var failure = Record.Exception(() =>
                {
                    using (then == "other-thread" ? null : reader)
                    {
                        inner = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
                        if (then == "went-on") db.GetCollection("rows").Count().Should().Be(Rows);
                        if (then == "read-on") reader.Read().Should().BeTrue();
                        if (then == "rollback") db.Rollback();
                        engine.OwnershipStage = stage => { if (stage == "result-reconciled") throw release; };
                        if (then == "other-thread") OnAnotherThread(() => ended = Record.Exception(() => reader.Dispose()));
                        if (then == "throw" || then == "rollback")
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
                    }
                });
                engine.OwnershipStage = null;

                inner.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                if (then == "throw" || then == "rollback")
                {
                    failure.Should().BeSameAs(inner);
                    Attached(failure, release, ReleaseKey);
                }
                else
                {
                    (failure ?? ended).Should().BeSameAs(release);
                    inner.Data.Contains(ReleaseKey).Should().BeFalse();
                }
                db.DropCollection("large");
            }
            file.Verify();
        }

        /// <summary>The engine stops while a row is read, and the end of the lost transaction fails before the read returns.</summary>
        [Fact]
        public void Failed_end_of_a_lost_transaction_does_not_hide_why_the_read_failed()
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var first = new FormatException("the transform failed");
            var release = new IOException("injected release failure");
            var armed = false;
            SharedEngine engine = null;
            var settings = Sharing(file, false);
            settings.ReadTransform = (collection, value) =>
            {
                if (!armed || collection != "large") return value;
                ((EngineState)Field(Core(engine), "_state")).Stop(new IOException("injected failure"));
                throw first;
            };
            using (engine = new SharedEngine(settings))
            {
                engine.BeginTrans().Should().BeTrue();
                using var reader = engine.Query("large", new Query());
                reader.Read().Should().BeTrue();
                reader.Read().Should().BeTrue();
                var failures = 0;
                engine.OwnershipStage = stage => { if (stage == "ended-transaction-thread" && failures++ == 0) throw release; };
                armed = true;

                var failure = Record.Exception(() => reader.Read());

                armed = false;
                engine.OwnershipStage = null;
                failures.Should().BeGreaterThan(0);
                failure.Should().BeSameAs(first);
                Attached(failure, release, ReleaseKey);
            }
        }

        /// <summary>A call is refused before it opens the database, and giving back the mutex fails.</summary>
        [Fact]
        public void Failed_admission_is_reported_when_the_mutex_release_fails()
        {
            using var file = new Database(null);
            file.Seed();
            var first = new IOException("injected admission failure");
            var release = new IOException("injected release failure");
            using (var engine = new SharedEngine(Sharing(file, false)))
            {
                engine.OwnershipStage = stage => { if (stage == "before-admission") throw first; };
                var failure = WithFailingRelease(release, () => engine.Insert("rows", new[] { Row(20) }, BsonAutoId.Int32));
                engine.OwnershipStage = null;

                failure.Should().BeSameAs(first);
                Attached(failure, release, ReleaseKey);
                OnAnotherThread(() => InsertWithPeer(file, Sharing(file, false)));
            }
            file.Verify(20);
        }

        /// <summary>Giving back the mutex, which this thread owns itself during the call, reports a failure once.</summary>
        private static Exception WithFailingRelease(Exception release, Action call)
        {
            var releases = 0;
            var caller = Thread.CurrentThread;
            SharedOwnershipEvents.Releasing = _ =>
            {
                if (Thread.CurrentThread != caller || releases++ != 0) return;
                throw release;
            };
            try { return Record.Exception(call); }
            finally { SharedOwnershipEvents.Releasing = null; }
        }

        /// <summary>A rebuild that cannot announce itself has nothing to end, but still gives back its maintenance.</summary>
        [Fact]
        public void Failed_begin_of_a_shared_rebuild_does_not_end_it()
        {
            using var file = new Database(null);
            file.Seed();
            var signals = new FailingSignals();
            var release = new IOException("injected maintenance failure");
            var settings = Sharing(file, false);
            SharedEngine engine = null;
            settings.SharedMaintenance = () =>
            {
                ((EngineSettings)Field(engine, "_settings")).CoordinationSignals = signals;
                return new FailingReader(release);
            };
            using (engine = new SharedEngine(settings))
            {
                engine.Insert("rows", new[] { Row(20) }, BsonAutoId.Int32);
                signals.Begin = new IOException("injected begin failure");
                signals.Release = new IOException("injected end failure");

                signals.Ended = 0;
                var failure = Record.Exception(() => engine.Rebuild(new RebuildOptions()));

                failure.Should().BeSameAs(signals.Begin);
                signals.Ended.Should().Be(0);
                Attached(failure, release, ReleaseKey);
                signals.Begin = signals.Release = null;
            }
            file.Verify(20);
        }

#if NET8_0_OR_GREATER
        /// <summary>A read of the cached snapshot fails, and then its lease cannot be given back.</summary>
        [MappedFact]
        public void Failed_end_of_a_cached_snapshot_does_not_hide_why_the_read_failed()
        {
            using var file = new MappedTestFile();
            var first = new IOException("injected read failure");
            var release = new IOException("injected lease failure");
            var settings = new EngineSettings { SharedOneFile = false, Filename = file };
            using (var engine = new SharedEngine(settings) { CoordinatedIdleLimit = TimeSpan.FromMinutes(1) })
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.GetCollection("rows").Insert(Row(20));
                for (var i = 0; i < 3; i++) db.GetCollection("rows").FindById(20);
                var snapshot = Property(engine, "_cachedSnapshot").GetValue(engine);
                var lease = Property(snapshot, "Lease");
                ((IDisposable)lease.GetValue(snapshot))?.Dispose();
                lease.SetValue(snapshot, new FailingReader(release));
                engine.CoordinationStage = stage => { if (stage == "admitted") throw first; };

                var failure = Record.Exception(() => db.GetCollection("rows").FindById(20));
                engine.CoordinationStage = null;

                failure.Should().BeSameAs(first);
                Attached(failure, release, ReleaseKey);
                db.GetCollection("rows").FindById(20)["_id"].AsInt32.Should().Be(20);
            }
            using var next = new LiteDatabase(new SharedEngine(settings));
            next.GetCollection("rows").Count().Should().Be(1);
        }

        private static PropertyInfo Property(object target, string name) =>
            target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic);
#endif
    }
}
