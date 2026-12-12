using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// C2-1-01 on the phase-4 line: the Direct host holds a facade's ReadTransform weakly.
    /// A collected callback must still count as configured; reading it as "no transform"
    /// admitted an incompatible facade whose every document read then threw
    /// ObjectDisposedException from the expired callback.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class DirectReadTransformExpiry_Tests : IDisposable
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-direct-transform-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        public DirectReadTransformExpiry_Tests() => Directory.CreateDirectory(_directory);

        [Fact]
        public void Host_whose_read_transform_was_collected_refuses_a_reopen_without_one()
        {
            var (callback, host) = AbandonTransformFacade(Filename);
            var lifecycle = Field(host, "_lifecycle");
            // Holding the host's lifecycle keeps the abandoned facade's queued release pending,
            // so the host stays live (one reference) while its callback is collected.
            Monitor.Enter(lifecycle);
            try
            {
                for (var attempt = 0; attempt < 50 && callback.IsAlive; attempt++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
                callback.IsAlive.Should().BeFalse("the host must not root the facade's ReadTransform");
                ((bool)Field(host, "_closed")).Should().BeFalse();
                ((int)Field(host, "_references")).Should().Be(1);

                LiteEngine accepted = null;
                try
                {
                    Action attach = () => accepted = new LiteEngine(new EngineSettings { Filename = Filename });
                    attach.Should().Throw<InvalidOperationException>().WithMessage("*Incompatible Direct engine settings*");
                }
                finally { accepted?.Dispose(); }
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
                using var cold = new LiteEngine(new EngineSettings { Filename = Filename });
                using var reader = cold.Query("docs", new Query());
                reader.Read().Should().BeTrue();
                reader.Current["value"].AsString.Should().Be("sentinel");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (WeakReference callback, DirectProcessHost host) AbandonTransformFacade(string filename)
        {
            var captured = new object();
            Func<string, BsonValue, BsonValue> transform = (collection, value) => { GC.KeepAlive(captured); return value; };
            var engine = new LiteEngine(new EngineSettings { Filename = filename, ReadTransform = transform });
            engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 1, ["value"] = "sentinel" } }, BsonAutoId.Int32);
            using (var reader = engine.Query("docs", new Query()))
            {
                reader.Read().Should().BeTrue();
                reader.Current["value"].AsString.Should().Be("sentinel");
            }
            var host = (DirectProcessHost)Field(engine, "_host");
            return (new WeakReference(transform), host);
        }

        private static object Field(object target, string name) =>
            target.GetType().GetField(name, Private).GetValue(target);

        public void Dispose()
        {
            try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
        }
    }
}
