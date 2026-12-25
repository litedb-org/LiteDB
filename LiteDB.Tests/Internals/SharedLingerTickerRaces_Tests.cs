#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S3a: races reported by a second reviewer (orchestrator leads 1 to 3),
    /// each forced at a named point.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerTickerRaces_Tests : SharedLingerDutyFixture
    {
        private long _offset;

        public SharedLingerTickerRaces_Tests() => SharedIdleTicker.Clock = () => Environment.TickCount64 + Interlocked.Read(ref _offset);

        public override void Dispose()
        {
            SharedIdleTicker.TickerStage = null;
            SharedParticipantRegistry.AttachStage = null;
            base.Dispose();
            SharedIdleTicker.Clock = null;
        }

        private void Expire() => Interlocked.Add(ref _offset, 2L * Lingering);

        private string Other(string name) => Path.Combine(_directory, name);

        private static SharedMemoryReaderTable Request(string filename, bool readOnly = false)
        {
            using var db = new LiteDatabase(new ConnectionString
            { Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = Lingering, ReadOnly = readOnly });
            db.GetCollection("docs").Count();
            return Engine(db).MappedReaderTable;
        }

        // Lead 1: a participant becomes idle while the cap's eviction of the oldest is between
        // taking it out of the idle set and counting its drain. Idle + draining must stay <= 9.
        [OneFileFact]
        public void Idle_entry_racing_an_eviction_never_makes_ten_hold_resources()
        {
            var tables = new List<SharedMemoryReaderTable>();
            for (var i = 0; i < SharedIdleTicker.Cap; i++) tables.Add(Request(Other("db" + i + ".db")));
            var oldest = tables[0];
            using var resume = new ManualResetEventSlim();
            SharedMemoryReaderTable racer = null;
            var raced = 0;
            SharedIdleTicker.TickerStage = (stage, table) =>
            {
                if (stage == "drain") resume.Wait(TimeSpan.FromSeconds(20)); // every drain holds its resources
                if (stage != "left-idle" || !ReferenceEquals(table, oldest) || Interlocked.Exchange(ref raced, 1) != 0) return;
                var entry = Task.Run(() => Request(Other("racer.db")));
                entry.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the racing idle entry does not wait for the evicting thread");
                racer = entry.Result;
            };
            try
            {
                tables.Add(Request(Other("db" + SharedIdleTicker.Cap + ".db")));
                raced.Should().Be(1);
                tables.Add(racer);
                var holding = tables.FindAll(table => !table.Closed).Count;
                holding.Should().BeLessOrEqualTo(SharedIdleTicker.Cap + 1, "I9: at most 8 idle and one drain hold resources");
                (SharedIdleTicker.Count + SharedIdleTicker.Draining).Should().BeLessOrEqualTo(SharedIdleTicker.Cap + 1);
            }
            finally { resume.Set(); }
            SharedIdleTicker.TickerStage = null;
            SpinWait.SpinUntil(() => SharedIdleTicker.Draining == 0, TimeSpan.FromSeconds(10)).Should().BeTrue();
        }

        // AS2-INPROC-07: the cap's eviction of the oldest is interrupted while it waits for that
        // participant's gate (an opener inspecting it holds the gate). The eviction never began,
        // so the participant must stay registered: the ticker is what closes it at its deadline.
        [OneFileFact]
        public void Interrupted_cap_eviction_keeps_the_oldest_registered_for_the_ticker()
        {
            var tables = new List<SharedMemoryReaderTable>();
            for (var i = 0; i < SharedIdleTicker.Cap; i++) tables.Add(Request(Other("db" + i + ".db")));
            var victim = tables[0];
            SharedIdleTicker.Count.Should().Be(SharedIdleTicker.Cap);
            using var cap = new ManualResetEventSlim();
            SharedIdleTicker.TickerStage = (stage, table) => { if (stage == "cap" && ReferenceEquals(table, victim)) cap.Set(); };
            var gate = typeof(SharedMemoryReaderTable).GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(victim);
            Exception failure = null;
            Thread ninth;
            lock (gate)
            {
                ninth = new Thread(() =>
                {
                    try { Request(Other("db" + SharedIdleTicker.Cap + ".db")); }
                    catch (Exception error) { failure = error; }
                }) { IsBackground = true };
                ninth.Start();
                cap.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue("the ninth idle entry evicts the oldest");
                SpinWait.SpinUntil(() => ninth.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(10)).Should().BeTrue();
                ninth.Interrupt();
                ninth.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
            }
            SharedIdleTicker.TickerStage = null;
            failure.Should().BeNull("the Dispose that enforced the cap never fails");
            victim.Closed.Should().BeFalse("the interrupted eviction never began to close it");
            SharedIdleTicker.Contains(victim).Should().BeTrue("a participant leaves the idle set only on a completed transition");

            Expire();
            SharedIdleTicker.Tick();
            SharedIdleTicker.Tick();
            SpinWait.SpinUntil(() => SharedIdleTicker.Draining == 0, TimeSpan.FromSeconds(20)).Should().BeTrue();
            victim.Closed.Should().BeTrue("the ticker closes the oldest participant once its linger expired");
            SharedIdleTicker.Contains(victim).Should().BeFalse();
        }

        // Lead 2: an opener inspects an idle participant (its map, admission and stamp) while the
        // tick's drain closes it. The opener must go cold, never fail on released resources. A
        // writable opener reads the map first; a read-only one goes straight to the admission
        // identity, where the reported NullReferenceException came from.
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Reopen_while_the_idle_participant_drains_goes_cold_without_an_error(bool readOnly)
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var idle = Request(Filename, readOnly);
            idle.Idle.Should().BeTrue();
            using var detached = new ManualResetEventSlim();
            SharedMemoryFinalClose.FinalCloseStage = stage => { if (stage == "dms-released") detached.Set(); };
            var inspected = 0;
            var released = false;
            SharedParticipantRegistry.AttachStage = stage =>
            {
                if (stage != "inspecting" || Interlocked.Exchange(ref inspected, 1) != 0) return;
                Expire();
                SharedIdleTicker.Tick();
                // Without a lifetime pin the drain unmaps the participant now. With one, it
                // waits for this inspection and the wait below times out. (A read-only participant
                // has no final close, so it reaches no stage: its close says that it is over.)
                released = SpinWait.SpinUntil(() => detached.IsSet || idle.Closed, TimeSpan.FromSeconds(1));
            };
            using (var db = new LiteDatabase(Connection(Lingering, readOnly)))
            {
                SharedParticipantRegistry.AttachStage = null;
                inspected.Should().Be(1);
                released.Should().BeFalse("the drain releases nothing while an opener inspects the participant");
                Engine(db).MappedReaderTable.Should().NotBeSameAs(idle, "the participant closed under the opener, which went cold");
                Docs(db).Should().Equal("1=saved");
                if (!readOnly) db.GetCollection("docs").Insert(Row(2));
            }
            idle.Closed.Should().BeTrue();
            SharedMemoryFinalClose.FinalCloseStage = null;
        }

        // Lead 3: the first use of Shared linger in a collectible load context happens inside an
        // Unloading handler, so the registry subscribes to Unloading while that event is raised and
        // its own handler never runs. The idle participant must still be released and the ticker
        // must not stay armed.
        [OneFileFact]
        public void Linger_first_used_inside_an_unloading_handler_leaves_nothing_armed()
        {
            var context = this.UnloadUsingLingerInHandler(out var probe);
            SpinWait.SpinUntil(() => probe(), TimeSpan.FromSeconds(5)).Should().BeTrue("the ticker shuts down once the context is unloading");
            probe = null;
            for (var attempt = 0; context.IsAlive && attempt < 50; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (context.IsAlive) Thread.Sleep(100);
            }
            context.IsAlive.Should().BeFalse("nothing of linger keeps the unloaded context alive");
            using var direct = new LiteDatabase(Other("unloading.db"));
            direct.GetCollection("docs").Count().Should().Be(0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private WeakReference UnloadUsingLingerInHandler(out Func<bool> released)
        {
            var context = new AssemblyLoadContext("linger-unloading-handler-" + Guid.NewGuid().ToString("N"), isCollectible: true);
            var assembly = context.LoadFromAssemblyPath(typeof(LiteDatabase).Assembly.Location);
            var used = new StrongBox<bool>();
            context.Unloading += Handler(assembly, Other("unloading.db"), used);
            context.Unload();
            used.Value.Should().BeTrue();
            released = Probe(new WeakReference(assembly.GetType("LiteDB.Client.Shared.SharedIdleTicker", true)));
            return new WeakReference(context);
        }

        // Separate methods, so neither closure holds what the other captures.
        private static Action<AssemblyLoadContext> Handler(Assembly assembly, string path, StrongBox<bool> used)
        {
            var database = assembly.GetType("LiteDB.LiteDatabase", true);
            var mapper = assembly.GetType("LiteDB.BsonMapper", true);
            return _ =>
            {
                var db = (IDisposable)database.GetConstructor(new[] { typeof(string), mapper })
                    .Invoke(new object[] { $"filename={path};connection=shared;shared one file=true;shared linger={Lingering}", null });
                db.Dispose();
                used.Value = true;
            };
        }

        private static Func<bool> Probe(WeakReference ticker)
        {
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            return () =>
            {
                if (!(ticker.Target is Type type)) return true;
                return !(bool)type.GetProperty("Armed", Flags).GetValue(null) && (int)type.GetProperty("Count", Flags).GetValue(null) == 0 &&
                    !(bool)type.GetProperty("WorkerRunning", Flags).GetValue(null);
            };
        }
    }
}
#endif
