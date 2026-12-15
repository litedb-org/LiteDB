using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S5 (design v2.3 section 6.1): a database opened from a Shared connection
    /// string reaches its connection only through a <see cref="SharedConnectionLease"/>. With
    /// <c>shared linger=0</c> every release disposes the connection; with the default (linger on since
    /// S8) an idle release of a one-file connection parks it instead, and nothing else changes.
    /// </summary>
    public sealed class SharedConnectionLease_Tests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

        private static ConnectionString Shared(string filename, int? linger = null)
        {
            var connection = new ConnectionString { Filename = filename, Connection = ConnectionType.Shared };
            if (linger.HasValue) connection.SharedLinger = linger.Value;
            return connection;
        }

        // Before the release: does the connection have a mapped (one-file) participant, which can linger?
        private static bool OneFile(SharedConnectionLease lease)
        {
#if NET8_0_OR_GREATER
            return lease.Engine.MappedReaderTable != null;
#else
            return false; // the mapped (one-file) stack exists only on .NET 8 and later
#endif
        }

        // How a release ended the connection. Linger 0: it is disposed. The default (linger on): an idle
        // release of a one-file connection parks it (not disposed); any other release disposes it.
        private static void Settled(SharedConnectionLease lease, int? linger, bool oneFile, string because)
        {
            if (linger == 0 || lease.Release != SharedLeaseRelease.Idle || !oneFile)
            {
                Disposed(lease.Engine).Should().BeTrue(because);
                lease.Parked.Should().BeFalse();
                return;
            }
            lease.Parked.Should().BeTrue("linger is on by default: an idle release parks the one-file connection");
            Disposed(lease.Engine).Should().BeFalse("a parked connection is not disposed");
        }

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["value"] = "v" + id };

        private static bool Disposed(SharedEngine engine) =>
            (int)typeof(SharedEngine).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine) != 0;

        private static int[] Ids(string filename)
        {
            using var db = new LiteDatabase(Shared(filename));
            return db.GetCollection("docs").FindAll().Select(doc => doc["_id"].AsInt32).OrderBy(id => id).ToArray();
        }

        /// <summary>Records the stages of one lease; other tests' leases are ignored.</summary>
        private sealed class Stages : IDisposable
        {
            private readonly SharedConnectionLease _lease;
            private readonly Action<string> _onStage;
            public readonly List<string> Seen = new List<string>();

            public Stages(SharedConnectionLease lease, Action<string> onStage = null)
            {
                _lease = lease;
                _onStage = onStage;
                SharedConnectionLease.LeaseStage = (stage, instance) =>
                {
                    if (!ReferenceEquals(instance, _lease)) return;
                    lock (this.Seen) this.Seen.Add(stage);
                    _onStage?.Invoke(stage);
                };
            }

            public bool Contains(string stage) { lock (this.Seen) return this.Seen.Contains(stage); }

            public void Dispose() => SharedConnectionLease.LeaseStage = null;
        }

        [Fact]
        public void Shared_connection_string_opens_through_a_lease_and_Direct_does_not()
        {
            using var file = new TempFile();
            using (var engine = Shared(file.Filename).CreateEngine())
            {
                var lease = engine.Should().BeOfType<SharedConnectionLease>().Subject;
                SharedConnectionLease.Unwrap(lease).Should().BeOfType<SharedEngine>().Which.Should().BeSameAs(lease.Engine);
                lease.Release.Should().Be(SharedLeaseRelease.None);
            }
            using var direct = new TempFile();
            using (var engine = new ConnectionString { Filename = direct.Filename, Connection = ConnectionType.Direct }.CreateEngine())
            {
                engine.Should().BeOfType<LiteEngine>();
                SharedConnectionLease.Unwrap(engine).Should().BeSameAs(engine);
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(null)]
        public void Captured_collection_after_Dispose_is_refused_and_reaches_no_connection(int? linger)
        {
            using var file = new TempFile();
            var db = new LiteDatabase(Shared(file.Filename, linger));
            var docs = db.GetCollection("docs");
            docs.Insert(Row(1));
            var lease = DatabaseEngine.Lease(db);
            var engine = lease.Engine;
            var oneFile = OneFile(lease);
            db.Dispose();

            lease.Released.Should().BeTrue();
            lease.Release.Should().Be(SharedLeaseRelease.Idle, "no call was in flight");
            Settled(lease, linger, oneFile, "without parking the release disposes the connection");

            using (var stages = new Stages(lease))
            {
                var calls = new Action[]
                {
                    () => docs.Insert(Row(2)),
                    () => docs.Upsert(Row(3)),
                    () => docs.Update(Row(1)),
                    () => docs.Delete(1),
                    () => docs.DeleteMany("1 = 1"),
                    () => docs.FindById(1),
                    () => docs.FindAll().ToList(),
                    () => docs.Count(),
                    () => docs.EnsureIndex("value"),
                    () => docs.DropIndex("value"),
                };
                foreach (var call in calls)
                {
                    var thrown = call.Should().Throw<Exception>().Which;
                    (thrown is ObjectDisposedException || thrown is LiteException { ErrorCode: LiteException.ENGINE_DISPOSED })
                        .Should().BeTrue($"a disposed database refuses the call, but got {thrown.GetType().Name}: {thrown.Message}");
                }
                // The lease itself refuses as well, also when the database's own check is passed.
                ((Action)(() => lease.Insert("docs", new[] { Row(4) }, BsonAutoId.ObjectId))).Should().Throw<ObjectDisposedException>();
                ((Action)(() => lease.Pragma(Pragmas.USER_VERSION))).Should().Throw<ObjectDisposedException>();
                stages.Contains("call-admitted").Should().BeFalse("no call reached the connection after the release");
            }

            Ids(file.Filename).Should().Equal(1);
        }

        [Fact]
        public void Every_member_of_a_released_lease_is_refused_before_it_reaches_the_connection()
        {
            using var file = new TempFile();
            var lease = (SharedConnectionLease)Shared(file.Filename).CreateEngine();
            using (var db = new LiteDatabase(lease, disposeOnClose: false)) db.GetCollection("docs").Insert(Row(1));
            lease.Dispose();

            var members = typeof(ILiteEngine).GetMethods().Where(method => method.Name != nameof(IDisposable.Dispose)).ToArray();
            members.Should().HaveCount(19, "a new ILiteEngine member must be forwarded through the lease check too");
            using var stages = new Stages(lease);
            foreach (var member in members)
            {
                var arguments = member.GetParameters().Select(parameter => parameter.ParameterType.IsValueType
                    ? Activator.CreateInstance(parameter.ParameterType) : null).ToArray();
                var call = (Action)(() => member.Invoke(lease, arguments));
                call.Should().Throw<TargetInvocationException>($"{member.Name} is refused")
                    .WithInnerException<ObjectDisposedException>();
            }
            stages.Contains("call-counted").Should().BeTrue();
            stages.Contains("call-admitted").Should().BeFalse();
        }

        [Theory]
        [InlineData(0)]
        [InlineData(null)]
        public void Every_release_disposes_the_connection_and_later_releases_wait_as_before(int? linger)
        {
            using var file = new TempFile();
            var lease = (SharedConnectionLease)Shared(file.Filename, linger).CreateEngine();
            lease.Insert("docs", new[] { Row(1) }, BsonAutoId.Int32);
            var oneFile = OneFile(lease);
            lease.Dispose();
            lease.Dispose();
            lease.Release.Should().Be(SharedLeaseRelease.Idle);
            Settled(lease, linger, oneFile, "with linger 0 every release disposes the connection");
            Ids(file.Filename).Should().Equal(1);
        }

        private static int InFlight(SharedConnectionLease lease) =>
            (int)typeof(SharedConnectionLease).GetField("_inFlight", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(lease);

        // A call that throws leaves no count behind: the next release finds the lease idle.
        [Fact]
        public void A_throwing_call_leaves_the_lease_idle_for_its_release()
        {
            using var file = new TempFile();
            var lease = (SharedConnectionLease)Shared(file.Filename).CreateEngine();
            lease.Insert("docs", new[] { Row(1) }, BsonAutoId.Int32);
            for (var i = 0; i < 2; i++)
            {
                ((Action)(() => lease.Insert("docs", new[] { Row(1) }, BsonAutoId.Int32))).Should().Throw<LiteException>()
                    .Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                InFlight(lease).Should().Be(0, "a throwing call returns its count exactly once");
            }
            lease.Dispose();
            lease.Release.Should().Be(SharedLeaseRelease.Idle, "no call is in flight after the failed ones returned");
            Ids(file.Filename).Should().Equal(1);
        }

        // After calls that threw, a call that is in flight still makes the release real: a count
        // returned twice by a throwing call would hide it.
        [Fact]
        public void A_call_in_flight_after_throwing_calls_still_makes_the_release_real()
        {
            using var file = new TempFile();
            var lease = (SharedConnectionLease)Shared(file.Filename).CreateEngine();
            lease.Insert("docs", new[] { Row(1) }, BsonAutoId.Int32);
            for (var i = 0; i < 2; i++)
                ((Action)(() => lease.Insert("docs", new[] { Row(1) }, BsonAutoId.Int32))).Should().Throw<LiteException>();
            using var admitted = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            Task call;
            using (new Stages(lease, stage =>
            {
                if (stage != "call-admitted") return;
                admitted.Set();
                resume.Wait(Wait).Should().BeTrue();
            }))
            {
                call = Task.Run(() => lease.Insert("docs", new[] { Row(2) }, BsonAutoId.Int32));
                admitted.Wait(Wait).Should().BeTrue();
                InFlight(lease).Should().Be(1);
                lease.Dispose();
                lease.Release.Should().Be(SharedLeaseRelease.InFlight);
                resume.Set();
                call.Invoking(task => task.Wait(Wait)).Should().Throw<AggregateException>()
                    .WithInnerException<ObjectDisposedException>();
            }
            InFlight(lease).Should().Be(0);
            Ids(file.Filename).Should().Equal(1);
        }

        // A release that waits for another thread's admitted call holds every later release until the
        // connection closed, as a second Dispose of the bare connection does.
        [Fact]
        public void A_second_release_returns_only_after_the_first_closed_the_connection()
        {
            using var file = new TempFile();
            var lease = (SharedConnectionLease)Shared(file.Filename).CreateEngine();
            lease.Insert("docs", new[] { Row(1) }, BsonAutoId.Int32);
            using var inside = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            IEnumerable<BsonDocument> Rows()
            {
                inside.Set();
                resume.Wait(Wait).Should().BeTrue();
                yield return Row(2);
            }
            var call = Task.Run(() => lease.Insert("docs", Rows(), BsonAutoId.Int32));
            inside.Wait(Wait).Should().BeTrue();
            var first = Task.Run(() => lease.Dispose());
            SpinWait.SpinUntil(() => lease.Released, Wait).Should().BeTrue();
            var second = Task.Run(() => lease.Dispose());
            Task.WaitAny(new Task[] { first, second }, TimeSpan.FromMilliseconds(300)).Should().Be(-1,
                "both releases wait while the admitted call runs");
            resume.Set();
            call.Wait(Wait).Should().BeTrue();
            call.Result.Should().Be(1, "the call was admitted before the release");
            first.Wait(Wait).Should().BeTrue();
            second.Wait(Wait).Should().BeTrue();
            lease.Release.Should().Be(SharedLeaseRelease.InFlight);
            Disposed(lease.Engine).Should().BeTrue();
            Ids(file.Filename).Should().Equal(1, 2);
        }

        // P2, order "call first": the call passed the lease check before the release. The release
        // sees it in flight and disposes the connection for real; the call then meets a disposed
        // connection. Driven through a collection captured from the database.
        [Fact]
        public void P2_call_admitted_before_the_release_makes_the_release_real()
        {
            using var file = new TempFile();
            var db = new LiteDatabase(Shared(file.Filename));
            var docs = db.GetCollection("docs");
            docs.Insert(Row(1));
            var lease = DatabaseEngine.Lease(db);
            using var admitted = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            Task call;
            using (new Stages(lease, stage =>
            {
                if (stage != "call-admitted") return;
                admitted.Set();
                resume.Wait(Wait).Should().BeTrue();
            }))
            {
                call = Task.Run(() => docs.Insert(Row(2)));
                admitted.Wait(Wait).Should().BeTrue();
                db.Dispose();
                lease.Release.Should().Be(SharedLeaseRelease.InFlight, "the release saw the admitted call");
                Disposed(lease.Engine).Should().BeTrue("a release with a call in flight disposes for real");
                resume.Set();
                call.Invoking(task => task.Wait(Wait)).Should().Throw<AggregateException>()
                    .WithInnerException<ObjectDisposedException>();
            }
            Ids(file.Filename).Should().Equal(1);
        }

        // P2, order "counted, then released": the call counted itself but had not read the flag when
        // the release ran. The release sees it in flight (real dispose) and the call is refused.
        [Fact]
        public void P2_call_counted_before_the_release_is_refused_and_the_release_is_real()
        {
            using var file = new TempFile();
            var lease = (SharedConnectionLease)Shared(file.Filename).CreateEngine();
            lease.Insert("docs", new[] { Row(1) }, BsonAutoId.Int32);
            using var counted = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            using (var stages = new Stages(lease, stage =>
            {
                if (stage != "call-counted" || counted.IsSet) return;
                counted.Set();
                resume.Wait(Wait).Should().BeTrue();
            }))
            {
                var call = Task.Run(() => lease.Insert("docs", new[] { Row(2) }, BsonAutoId.Int32));
                counted.Wait(Wait).Should().BeTrue();
                lease.Dispose();
                lease.Release.Should().Be(SharedLeaseRelease.InFlight);
                Disposed(lease.Engine).Should().BeTrue();
                resume.Set();
                call.Invoking(task => task.Wait(Wait)).Should().Throw<AggregateException>()
                    .WithInnerException<ObjectDisposedException>();
                stages.Contains("call-admitted").Should().BeFalse("the call read the released flag and stopped");
            }
            Ids(file.Filename).Should().Equal(1);
        }

        // P2, order "release first": the release set the flag and has not read the in-flight count
        // when a call arrives. The call is refused before it reaches the connection; the release
        // then finds nothing in flight (S6 would offer the connection for parking here).
        [Theory]
        [InlineData(0)]
        [InlineData(null)]
        public void P2_call_after_the_release_flag_is_refused_before_it_reaches_the_connection(int? linger)
        {
            using var file = new TempFile();
            var db = new LiteDatabase(Shared(file.Filename, linger));
            db.GetCollection("docs").Insert(Row(1));
            var lease = DatabaseEngine.Lease(db);
            var oneFile = OneFile(lease);
            using var released = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            Task dispose;
            using (var stages = new Stages(lease, stage =>
            {
                if (stage != "dispose-released") return;
                released.Set();
                resume.Wait(Wait).Should().BeTrue();
            }))
            {
                dispose = Task.Run(() => db.Dispose());
                released.Wait(Wait).Should().BeTrue();
                // A caller holding the lease directly: the database's own check cannot refuse it.
                ((Action)(() => lease.Insert("docs", new[] { Row(2) }, BsonAutoId.Int32))).Should().Throw<ObjectDisposedException>();
                ((Action)(() => lease.Query("docs", Query.All()))).Should().Throw<ObjectDisposedException>();
                resume.Set();
                dispose.Wait(Wait).Should().BeTrue();
                stages.Contains("call-admitted").Should().BeFalse("never a call on a released connection");
            }
            lease.Release.Should().Be(SharedLeaseRelease.Idle);
            Settled(lease, linger, oneFile, "with linger 0 the idle release disposes too");
            Ids(file.Filename).Should().Equal(1);
        }

        // P2 unforced: a call that observes the release after it was admitted, and is still in flight
        // when the release decides, always made the release real. Kills an ordering that reads the flag
        // before counting the call.
        [Theory]
        [InlineData(0)]
        [InlineData(null)]
        public void P2_racing_call_and_release_never_leave_an_admitted_call_behind_an_idle_release(int? linger)
        {
            using var file = new TempFile();
            using (var seed = new LiteDatabase(Shared(file.Filename, linger))) seed.GetCollection("docs").Insert(Row(1));
            var lateAdmissions = 0;
            var violations = new List<string>();
            SharedConnectionLease current = null;
            // Only this round's lease counts: the hook is process-wide, and a lease of another test released
            // while its own call is in flight (an InFlight release, correct) would otherwise be counted here.
            // A flag seen here does not alone mean the release saw the call: the release may read the count
            // only after the call has finished (Idle, correct). So a late-admitted call is held in flight
            // until the release has decided; only then must the release have seen it.
            SharedConnectionLease.LeaseStage = (stage, instance) =>
            {
                if (stage != "call-admitted" || !ReferenceEquals(instance, Volatile.Read(ref current)) || !instance.Released) return;
                Interlocked.Increment(ref lateAdmissions);
                var held = System.Diagnostics.Stopwatch.StartNew();
                while (instance.Release == SharedLeaseRelease.None && held.Elapsed < Wait) Thread.Yield();
            };
            try
            {
                for (var round = 0; round < 40; round++)
                {
                    var lease = (SharedConnectionLease)Shared(file.Filename, linger).CreateEngine();
                    Volatile.Write(ref current, lease);
                    lease.Pragma(Pragmas.USER_VERSION);
                    var oneFile = OneFile(lease);
                    var before = Volatile.Read(ref lateAdmissions);
                    using var start = new Barrier(2);
                    var call = Task.Run(() =>
                    {
                        start.SignalAndWait();
                        try { lease.Pragma(Pragmas.USER_VERSION); }
                        catch (ObjectDisposedException) { }
                    });
                    start.SignalAndWait();
                    lease.Dispose();
                    call.Wait(Wait).Should().BeTrue();
                    var admittedLate = Volatile.Read(ref lateAdmissions) != before;
                    if (admittedLate && lease.Release != SharedLeaseRelease.InFlight)
                        violations.Add($"round {round}: admitted after the flag, release {lease.Release}");
                    Settled(lease, linger, oneFile, "an in-flight release, or any release with linger 0, disposes");
                }
            }
            finally { SharedConnectionLease.LeaseStage = null; }
            violations.Should().BeEmpty();
            Ids(file.Filename).Should().Equal(1);
        }

        // Dispose from inside one of the lease's own calls: the release sees the call in flight and
        // the connection's own self-dispose rules apply, exactly as with the bare connection.
        [Fact]
        public void Release_from_inside_a_lease_call_behaves_as_disposing_the_bare_connection()
        {
            using var bareFile = new TempFile();
            using var leasedFile = new TempFile();
            var bare = Reentrant(bareFile.Filename, settings => new SharedEngine(settings));
            SharedConnectionLease lease = null;
            var leased = Reentrant(leasedFile.Filename, settings => lease = new SharedConnectionLease(new SharedEngine(settings)));

            leased.Should().Be(bare);
            lease.Release.Should().Be(SharedLeaseRelease.InFlight);
            Disposed(lease.Engine).Should().BeTrue();
        }

        private static string Reentrant(string filename, Func<EngineSettings, ILiteEngine> open)
        {
            var engine = open(new EngineSettings { Filename = filename });
            engine.Insert("docs", new[] { Row(1) }, BsonAutoId.Int32);
            IEnumerable<BsonDocument> Rows()
            {
                yield return Row(2);
                engine.Dispose();
                yield return Row(3);
            }
            string outcome;
            try { outcome = "inserted " + engine.Insert("docs", Rows(), BsonAutoId.Int32); }
            catch (Exception ex) { outcome = "threw " + ex.GetType().Name; }
            string after;
            try { engine.Pragma(Pragmas.USER_VERSION); after = "usable"; }
            catch (Exception ex) { after = "then " + ex.GetType().Name; }
            engine.Dispose();
            return $"{outcome}; {after}; rows {string.Join(",", Ids(filename))}";
        }
    }
}
