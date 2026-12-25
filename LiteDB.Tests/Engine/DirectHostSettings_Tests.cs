using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Which settings route an engine through the Direct host, and what the static host
    /// registry may retain from a facade's settings.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class DirectHostSettings_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-direct-settings-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        public DirectHostSettings_Tests() => Directory.CreateDirectory(_directory);

        [Fact]
        public void Filename_with_only_a_custom_temp_stream_takes_host_admission()
        {
            // A2-6-01: the data and WAL are the physical files, so a custom TempStream must not
            // bypass native admission. Bypassing let its Rebuild rekey a live host to the
            // replacement file while that host kept its stale core for later openers.
            using (var owner = new LiteDatabase(Filename))
            {
                owner.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                owner.Checkpoint();
                using var bypass = new MemoryStream();
                Action attach = () => { using var engine = new LiteEngine(new EngineSettings { Filename = Filename, TempStream = bypass }); };
                attach.Should().Throw<InvalidOperationException>().WithMessage("*Incompatible Direct engine settings*");
                Assert.NotNull(owner.GetCollection("docs").FindById(1));
            }

            // Without a live host it opens the host itself, with its TempStream, and maintains
            // it through the host. Peers must present the same TempStream.
            using var temp = new MemoryStream();
            var settings = new EngineSettings { Filename = Filename, TempStream = temp };
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.Rebuild();
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                using (var peer = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = Filename, TempStream = temp }), disposeOnClose: true))
                    peer.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2 });
                Action plain = () => { using var other = new LiteDatabase(Filename); };
                plain.Should().Throw<InvalidOperationException>().WithMessage("*Incompatible Direct engine settings*");
            }
            for (var open = 0; open < 2; open++)
            {
                using var cold = new LiteDatabase(Filename);
                cold.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2 });
            }
        }

        [Fact]
        public void Filename_with_a_custom_log_stream_takes_host_admission()
        {
            // A2-6-01, LogStream form: the data file is still physical. Bypassing admission let
            // this engine rebuild (replace) the file under a live host, and an insert the owner
            // acknowledged afterwards was missing on cold reopen.
            using (var owner = new LiteDatabase(Filename))
            {
                owner.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                owner.Checkpoint();
                using var bypass = new MemoryStream();
                Action attach = () => { using var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = bypass }); };
                attach.Should().Throw<InvalidOperationException>().WithMessage("*Incompatible Direct engine settings*");
                owner.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 3 });
                owner.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 3 });
            }
            using (var cold = new LiteDatabase(Filename))
                cold.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 3 });

            // Without a live host it opens the host itself with its LogStream; peers must
            // present the same LogStream, and its checkpoint reaches the physical data file.
            using var log = new MemoryStream();
            using (var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                using (var peer = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log }), disposeOnClose: true))
                    peer.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2, 3 });
                Action plain = () => { using var other = new LiteDatabase(Filename); };
                plain.Should().Throw<InvalidOperationException>().WithMessage("*Incompatible Direct engine settings*");
                db.Checkpoint();
            }
            for (var open = 0; open < 2; open++)
            {
                using var cold = new LiteDatabase(Filename);
                cold.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2, 3 });
            }
        }

#if NET8_0_OR_GREATER
        [Theory]
        [InlineData("temp-stream")]
        [InlineData("log-stream")]
        public void Shared_engine_with_a_custom_auxiliary_stream_takes_shared_native_admission(string stream)
        {
            // Same predicate as Direct: a Shared engine on the physical data file takes shared
            // native admission and is refused next to a live Direct host instead of writing.
            EngineSettings Settings() => stream == "temp-stream"
                ? new EngineSettings { Filename = Filename, TempStream = new MemoryStream() }
                : new EngineSettings { Filename = Filename, LogStream = new MemoryStream() };
            using (var direct = new LiteDatabase(Filename))
            {
                direct.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                Action shared = () =>
                {
                    using var engine = new SharedEngine(Settings());
                    engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
                };
                shared.Should().Throw<IOException>().WithMessage("Database admission refused*Incompatible local Direct/Shared access*");
                direct.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
            }
            using (var cold = new LiteDatabase(Filename))
                cold.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
            if (stream == "temp-stream")
            {
                // Without a Direct host, Shared engines with their own TempStreams coexist.
                using var a = new SharedEngine(Settings());
                using var b = new SharedEngine(Settings());
                a.Insert("docs", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
                using var reader = b.Query("docs", new Query());
                var count = 0;
                while (reader.Read()) count++;
                count.Should().Be(2);
            }
        }
#endif

        [Fact]
        public void Live_facade_keeps_its_read_transform_alive()
        {
            // The host holds the callback weakly, so the facade is its only strong root. A live
            // facade whose caller kept no reference to the delegate must still transform reads.
            using (var seed = new LiteDatabase(Filename)) seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            using var db = OpenWithUnheldTransform(Filename);
            for (var i = 0; i < 5; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            db.GetCollection("docs").FindById(1)["t"].AsInt32.Should().Be(7);
            db.GetCollection("docs").FindAll().Single()["t"].AsInt32.Should().Be(7);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static LiteDatabase OpenWithUnheldTransform(string filename)
        {
            var captured = new object();
            return new LiteDatabase(new LiteEngine(new EngineSettings
            {
                Filename = filename,
                ReadTransform = (collection, value) =>
                {
                    GC.KeepAlive(captured);
                    if (value is BsonDocument document) document["t"] = 7;
                    return value;
                }
            }), disposeOnClose: true);
        }

        [Fact]
        public void Abandoned_facade_captured_by_its_read_transform_is_released()
        {
            // w1-01-1: the static host registry must not root a ReadTransform that captures its
            // facade, or the abandoned facade never reaches its finalizer and keeps the host open.
            var closed = 0;
            DirectProcessHost.BeforeFinalClose = file =>
            {
                if (file == DatabaseFileIdentity.CanonicalPath(Filename)) Interlocked.Increment(ref closed);
            };
            var (owner, engine) = AbandonTransformOwner(Filename);
            try
            {
                for (var attempt = 0; attempt < 50 && (owner.IsAlive || engine.IsAlive || Volatile.Read(ref closed) == 0); attempt++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    DirectFacadeLifetime.Drain();
                    if (Volatile.Read(ref closed) == 0) Thread.Sleep(10);
                }
                owner.IsAlive.Should().BeFalse("the host must hold the facade's ReadTransform only weakly");
                engine.IsAlive.Should().BeFalse();
                Volatile.Read(ref closed).Should().Be(1, "the abandoned facade's final release closes the host");
            }
            finally
            {
                // Keep a failing run from leaking its host into later tests.
                (owner.Target as TransformOwner)?.Engine.Dispose();
                DirectProcessHost.BeforeFinalClose = null;
            }

            using var fresh = new LiteDatabase(Filename);
            fresh.GetCollection("docs").FindById(1)["seen"].AsBoolean.Should().BeFalse("the committed row is untransformed");
        }

        [Fact]
        public void Expired_read_transform_still_refuses_an_attach_without_one()
        {
            // C2-1-01: once the host holds the callback weakly, a collected callback must still
            // count as configured. Treating it as "no transform" admits an incompatible facade,
            // whose reads then fail on the expired callback.
            var (callback, host) = AbandonTransformFacade(Filename);
            var lifecycle = Field(host, "_lifecycle");
            Monitor.Enter(lifecycle);
            try
            {
                // Holding the host's lifecycle keeps the queued final release pending.
                for (var attempt = 0; attempt < 50 && callback.IsAlive; attempt++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
                callback.IsAlive.Should().BeFalse("the host must not root the facade's ReadTransform");
                ((bool)Field(host, "_closed")).Should().BeFalse();
                ((int)Field(host, "_references")).Should().Be(1);

                Action attach = () => { using var engine = new LiteEngine(new EngineSettings { Filename = Filename }); };
                attach.Should().Throw<InvalidOperationException>().WithMessage("*Incompatible Direct engine settings*");
                ((int)Field(host, "_references")).Should().Be(1);
            }
            finally { Monitor.Exit(lifecycle); }

            for (var attempt = 0; attempt < 500 && !(bool)Field(host, "_closed"); attempt++)
            {
                DirectFacadeLifetime.Drain();
                Thread.Sleep(10);
            }
            ((bool)Field(host, "_closed")).Should().BeTrue("the queued release completes once the lifecycle is free");
            for (var open = 0; open < 2; open++)
            {
                // A closing host is awaited by Attach; the reopen then builds a fresh host.
                using var cold = new LiteDatabase(Filename);
                cold.GetCollection("docs").FindById(1)["value"].AsString.Should().Be("sentinel");
            }
        }

        private sealed class TransformOwner
        {
            internal LiteEngine Engine;
            internal BsonValue Transform(string collection, BsonValue value)
            {
                if (value is BsonDocument document && Engine != null) document["seen"] = true;
                return value;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (WeakReference owner, WeakReference engine) AbandonTransformOwner(string filename)
        {
            var owner = new TransformOwner();
            owner.Engine = new LiteEngine(new EngineSettings { Filename = filename, ReadTransform = owner.Transform });
            owner.Engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 1, ["seen"] = false } }, BsonAutoId.Int32);
            using (var reader = owner.Engine.Query("docs", new Query()))
            {
                reader.Read().Should().BeTrue();
                reader.Current["seen"].AsBoolean.Should().BeTrue("the live callback runs");
            }
            return (new WeakReference(owner), new WeakReference(owner.Engine));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (WeakReference callback, DirectProcessHost host) AbandonTransformFacade(string filename)
        {
            var captured = new object();
            Func<string, BsonValue, BsonValue> transform = (collection, value) => { GC.KeepAlive(captured); return value; };
            var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = filename, ReadTransform = transform }), disposeOnClose: true);
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "sentinel" });
            db.GetCollection("docs").FindById(1)["value"].AsString.Should().Be("sentinel");
            var engine = typeof(LiteDatabase).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(db);
            var host = (DirectProcessHost)Field(engine, "_host");
            return (new WeakReference(transform), host);
        }

        private static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);

        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);
    }
}
