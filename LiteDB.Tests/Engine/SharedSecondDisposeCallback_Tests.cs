using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A second Dispose on another thread waits for the first to finish, but not from code the
    /// first Dispose itself waits for. Two such places run a caller stream callback on a thread with
    /// no public call admitted: the open of a pin's core before the pin is published (the first
    /// Dispose waits for that acquiring thread), and a core's teardown when a result is disposed
    /// (the teardown holds the lock the first Dispose needs). A second Dispose from either callback
    /// returns at once; it must not wait out DisposeCallWait (10 s) against the first.
    /// </summary>
    [Collection(nameof(SharedPeerCallbackCollection))]
    public class SharedSecondDisposeCallback_Tests : SharedPeerCallbackFixture
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(3);
        private static readonly FieldInfo Disposed = typeof(SharedEngine).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo DisposingThread = typeof(SharedEngine).GetField("_disposingThread", BindingFlags.Instance | BindingFlags.NonPublic);

        [Fact]
        public void Second_dispose_from_the_open_of_an_unpublished_pin_returns_at_once()
        {
            this.Seed(this.Filename, encrypted: false, rows: 200);
            var data = this.Track(CallbackFile.Open(this.Filename));
            var log = this.Track(CallbackFile.Open(FileHelper.GetLogFile(this.Filename)));
            var engine = this.Track(new SharedEngine(new EngineSettings
            {
                SharedOneFile = false, Filename = this.Filename, DataStream = data, LogStream = log,
                // A transform keeps the result streaming under a reader lease, so a write on this thread pins.
                ReadTransform = (_, value) => value
            }));
            engine.PinIdleLimit = TimeSpan.FromMinutes(10);
            engine.PinHoldLimit = TimeSpan.FromMinutes(10);
            using var inCallback = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            Thread owner = null;
            bool? published = null;
            TimeSpan? nested = null;
            Exception nestedError = null, insertError = null;

            var a = new Thread(() =>
            {
                owner = Thread.CurrentThread;
                using var reader = engine.Query("rows", new Query());
                reader.Read().Should().BeTrue();
                engine.Pin.Should().BeNull("the leased result holds no pin yet");
                data.Arm(() =>
                {
                    // Opening the pin's core on this thread: acquiring, not yet published.
                    published = engine.Pin != null;
                    inCallback.Set();
                    goOn.Wait(Wait);
                    var elapsed = Stopwatch.StartNew();
                    nestedError = Record.Exception(() => engine.Dispose());
                    nested = elapsed.Elapsed;
                }, Thread.CurrentThread);
                insertError = Record.Exception(() => engine.Insert("rows", new[] { Row(1000) }, BsonAutoId.Int32));
            }) { IsBackground = true };
            a.Start();
            Task<TimeSpan> first = null;
            try
            {
                inCallback.Wait(Wait).Should().BeTrue("the write must open the pin's core through the caller stream");
                first = Task.Run(() => { var elapsed = Stopwatch.StartNew(); engine.Dispose(); return elapsed.Elapsed; });
                AwaitFirstDispose(engine);
            }
            finally { goOn.Set(); }
            a.Join(Wait).Should().BeTrue();
            first.Wait(Wait).Should().BeTrue();

            published.Should().BeFalse("the callback must run before the pin is published");
            nestedError.Should().BeNull("a repeated Dispose is a no-op");
            nested.Should().NotBeNull();
            nested.Value.Should().BeLessThan(Promptly, "the first Dispose waits for this acquiring thread, so this one must not wait for it");
            first.Result.Should().BeLessThan(Promptly, "the acquisition gives up once the callback returned");
            insertError.Should().BeOfType<ObjectDisposedException>("publication after Dispose started is refused");

            this.CloseAll();
            for (var reopen = 0; reopen < 2; reopen++) VerifyCold(this.Filename, false, Enumerable.Range(1, 200).ToArray());
        }

        [Fact]
        public void Second_dispose_from_a_result_teardown_returns_at_once()
        {
            this.Seed(this.Filename, encrypted: false);
            var data = this.Track(CallbackFile.Open(this.Filename));
            var log = this.Track(CallbackFile.Open(FileHelper.GetLogFile(this.Filename)));
            var engine = this.Track(new SharedEngine(new EngineSettings
            {
                SharedOneFile = false, Filename = this.Filename, DataStream = data, LogStream = log,
                ReadTransform = (_, value) => value
            }));
            engine.PinIdleLimit = TimeSpan.FromMinutes(10);
            engine.PinHoldLimit = TimeSpan.FromMinutes(10);
            using var inCallback = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            TimeSpan? nested = null;
            Exception nestedError = null, workerError = null;
            var big = Enumerable.Range(100, 60).Select(id => { var row = Row(id); row["payload"] = new string('p', 4000); return row; }).ToArray();

            var a = new Thread(() => workerError = Record.Exception(() =>
            {
                // Streamed under the mutex: disposing it closes the core (checkpoint) outside any public call.
                var reader = engine.Query("sentinel", new Query { ForUpdate = true });
                engine.MutexOwner.IsHeld.Should().BeTrue();
                engine.Insert("rows", big, BsonAutoId.Int32);
                data.Arm(() =>
                {
                    inCallback.Set();
                    goOn.Wait(Wait);
                    var elapsed = Stopwatch.StartNew();
                    nestedError = Record.Exception(() => engine.Dispose());
                    nested = elapsed.Elapsed;
                }, Thread.CurrentThread);
                reader.Dispose();
            })) { IsBackground = true };
            a.Start();
            Task<TimeSpan> first = null;
            try
            {
                inCallback.Wait(Wait).Should().BeTrue("the close checkpoint must write the caller stream");
                first = Task.Run(() => { var elapsed = Stopwatch.StartNew(); engine.Dispose(); return elapsed.Elapsed; });
                AwaitFirstDispose(engine);
            }
            finally { goOn.Set(); }
            a.Join(Wait).Should().BeTrue();
            first.Wait(Wait).Should().BeTrue();

            workerError.Should().BeNull();
            nestedError.Should().BeNull("a repeated Dispose inside the teardown returns, it does not reenter");
            nested.Should().NotBeNull();
            nested.Value.Should().BeLessThan(Promptly, "the first Dispose needs this teardown's lock, so this one must not wait for it");
            first.Result.Should().BeLessThan(Promptly, "the first Dispose finishes once the teardown returned");

            this.CloseAll();
            for (var reopen = 0; reopen < 2; reopen++)
                VerifyCold(this.Filename, false, new[] { 1 }.Concat(Enumerable.Range(100, 60)).ToArray());
        }

        // The first Dispose has marked the connection disposed and named itself; it is now waiting
        // (for the acquiring thread, or for the teardown's lock). No fixed sleep.
        private static void AwaitFirstDispose(SharedEngine engine)
        {
            var waited = Stopwatch.StartNew();
            while ((int)Disposed.GetValue(engine) == 0 || DisposingThread.GetValue(engine) == null)
            {
                waited.Elapsed.Should().BeLessThan(Wait, "the first Dispose must start");
                Thread.Sleep(1);
            }
        }

        /// <summary>A file stream that runs one armed callback on the first Read, Length or Write on one thread.</summary>
        private sealed class CallbackFile : FileStream
        {
            private Action _callback;
            private Thread _on;

            private CallbackFile(string path)
                : base(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete) { }

            private CallbackFile(SafeFileHandle handle) : base(handle, FileAccess.ReadWrite) { }

            internal static CallbackFile Open(string path)
            {
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return new CallbackFile(path);
                // Darwin FileStream(path) adds a whole-file flock incompatible with native admission.
                var handle = Client.Shared.DatabaseFileIdentity.Open(path, readOnly: false, create: true);
                try { return new CallbackFile(handle); }
                catch { handle.Dispose(); throw; }
            }

            internal void Arm(Action callback, Thread on)
            {
                Volatile.Write(ref _on, on);
                Volatile.Write(ref _callback, callback);
            }

            private void Fire()
            {
                if (!ReferenceEquals(Volatile.Read(ref _on), Thread.CurrentThread)) return;
                Interlocked.Exchange(ref _callback, null)?.Invoke();
            }

            public override long Length { get { this.Fire(); return base.Length; } }

            public override int Read(byte[] array, int offset, int count)
            {
                this.Fire();
                return base.Read(array, offset, count);
            }

            public override void Write(byte[] array, int offset, int count)
            {
                this.Fire();
                base.Write(array, offset, count);
            }
#if NETCOREAPP
            public override int Read(Span<byte> buffer)
            {
                this.Fire();
                return base.Read(buffer);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                this.Fire();
                base.Write(buffer);
            }
#endif
        }
    }
}
