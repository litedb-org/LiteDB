#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    public class SharedPlatformWake_Tests
    {
        [Theory]
        [InlineData("00000000-0000-0000-0000-000000000000")]
        [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff")]
        [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
        public void Darwin_name_fits_native_limit_without_losing_authority_bits(string value)
        {
            var authority = Guid.Parse(value);
            var name = SharedWakeSignal.DarwinName(authority);
            name.Length.Should().BeLessThan(31);
            name.Should().StartWith("/ldb-w-");
            var encoded = name.Substring(7);
            encoded.Should().NotContain("/").And.NotContain("=").And.NotContain("+");
            new Guid(Convert.FromBase64String(encoded.Replace('-', '+').Replace('_', '/') + "=="))
                .Should().Be(authority);
        }

        [Fact]
        public void Native_backend_opens_peer_handles_and_recreates_a_retired_authority()
        {
            var authority = Guid.NewGuid();
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                SharedWakeSignal.Open(authority).Should().BeNull("Linux uses the mapped futex directly");
                return;
            }
            for (var repeat = 0; repeat < 2; repeat++)
            {
                try
                {
                    using var first = SharedWakeSignal.Open(authority);
                    using var peer = SharedWakeSignal.Open(authority);
                    first.Should().NotBeNull();
                    peer.Should().NotBeNull();
                    AssertDarwinNameExists(authority, false);
                    first.Prepare();
                    AssertDarwinNameExists(authority, true);
                    VerifyWake(first, peer, authority);
                    first.Dispose();
                    first.Dispose();
                    VerifyWake(peer, peer, authority);
                }
                finally { SharedWakeSignal.Retire(authority); }
                AssertDarwinNameExists(authority, false);
            }
        }

        /// <summary>
        /// Another account created the wake name with rights that keep this one out, as an account with
        /// its own desktop session (Windows) or with the usual umask (macOS) does. Only the hint is lost:
        /// the signal opens and still wakes for this process.
        /// </summary>
        [Fact]
        public void A_wake_name_that_denies_this_account_costs_only_the_hint()
        {
            var authority = Guid.NewGuid();
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                SharedWakeSignal.Open(authority).Should().BeNull("the futex word lies in the mapped file and needs no name");
                return;
            }
            using var denied = DenyWakeName(authority);
            try
            {
                using var signal = SharedWakeSignal.Open(authority);
                signal.Prepare();
                using var waiting = new ManualResetEventSlim();
                var waiter = Task.Run(() => { waiting.Set(); signal.Wait(30000); });
                waiting.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                signal.Wake();
                waiter.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("a request of this process still wakes its holder");
                waiter.GetAwaiter().GetResult();
            }
            finally { SharedWakeSignal.Retire(authority); }
        }

        /// <summary>The Windows event belongs to the machine, and every account may wait for it and set it.</summary>
        [Fact]
        public void The_windows_wake_name_is_global_and_open_to_every_account()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            var authority = Guid.NewGuid();
            using var signal = SharedWakeSignal.Open(authority);
            using var named = EventWaitHandle.OpenExisting("Global\\" + SharedWakeSignal.WindowsName(authority));
            GetSecurityInfo(named.SafeWaitHandle, 6, 4, IntPtr.Zero, IntPtr.Zero, out _, IntPtr.Zero, out var descriptor).Should().Be(0);
            try
            {
                ConvertSecurityDescriptorToStringSecurityDescriptor(descriptor, 1, 4, out var text, IntPtr.Zero).Should().BeTrue();
                try { Marshal.PtrToStringUni(text).Should().Be("D:(A;;0x1f0003;;;WD)", "EVENT_ALL_ACCESS for Everyone"); }
                finally { LocalFree(text); }
            }
            finally { LocalFree(descriptor); }
        }

        private static IDisposable DenyWakeName(Guid authority)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // An empty DACL denies everybody.
                ConvertStringSecurityDescriptorToSecurityDescriptor("D:", 1, out var descriptor, IntPtr.Zero).Should().BeTrue();
                try
                {
                    var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
                    var created = CreateEvent(ref attributes, false, false, "Global\\" + SharedWakeSignal.WindowsName(authority));
                    created.IsInvalid.Should().BeFalse();
                    Assert.Throws<UnauthorizedAccessException>(() => EventWaitHandle.OpenExisting("Global\\" + SharedWakeSignal.WindowsName(authority)));
                    return created;
                }
                finally { LocalFree(descriptor); }
            }
            // O_CREAT with mode 0; on Apple arm64 the variadic arguments are on the stack.
            var semaphore = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? sem_open_arm64(SharedWakeSignal.DarwinName(authority), 0x0200, 0, 0, 0, 0, 0, 0, 0, 0)
                : sem_open_create(SharedWakeSignal.DarwinName(authority), 0x0200, 0, 0);
            semaphore.Should().NotBe(new IntPtr(-1));
            sem_close(semaphore);
            sem_open(SharedWakeSignal.DarwinName(authority), 0).Should().Be(new IntPtr(-1));
            Marshal.GetLastWin32Error().Should().Be(13, "EACCES");
            return new MemoryStream();
        }

        internal static void AssertDarwinNameExists(Guid authority, bool expected)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return;
            var handle = sem_open(SharedWakeSignal.DarwinName(authority), 0);
            var error = Marshal.GetLastWin32Error();
            var exists = handle != new IntPtr(-1);
            if (exists) sem_close(handle);
            exists.Should().Be(expected);
            if (!expected) error.Should().Be(2, "the name must be absent, not merely inaccessible");
        }

        internal static void AssertNativeNameExists(Guid authority, bool expected)
        {
            AssertDarwinNameExists(authority, expected);
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            var exists = EventWaitHandle.TryOpenExisting("Global\\" + SharedWakeSignal.WindowsName(authority), out var handle);
            handle?.Dispose();
            exists.Should().Be(expected);
        }

        [Fact]
        public void Mapped_rekey_drains_native_waiters_retires_the_old_name_and_accepts_new_peer_wakes()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                SharedWakeSignal.Open(Guid.NewGuid()).Should().BeNull();
                return;
            }
            var original = Guid.NewGuid();
            var replacement = Guid.NewGuid();
            var path = Path.Combine(SharedMappedDirectory.Root, "wake-rekey-" + original.ToString("N"));
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose);
            file.SetLength(SharedMemoryLayout.Blocks);
            try
            {
                using var map = new SharedMemoryMap(file, file.Length, original);
                map.PrepareWake();
                using var entered = new ManualResetEventSlim();
                using var allowWait = new ManualResetEventSlim();
                using var rekeyStarted = new ManualResetEventSlim();
                map.WaitObserved = (stage, _) =>
                {
                    if (stage != "syscall") return;
                    entered.Set();
                    allowWait.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                };
                var waiting = Task.Run(() => map.WaitWake(map.Load(SharedMemoryLayout.WriterWake), 20));
                Task changing = null;
                try
                {
                    entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                    changing = Task.Run(() => { rekeyStarted.Set(); map.RekeyWake(original, replacement); });
                    rekeyStarted.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                    changing.Wait(TimeSpan.FromMilliseconds(50)).Should().BeFalse("the native waiter still owns its handle");
                    AssertNativeNameExists(original, true);
                    AssertNativeNameExists(replacement, false);
                }
                finally
                {
                    allowWait.Set();
                    waiting.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                    waiting.GetAwaiter().GetResult();
                    if (changing != null)
                    {
                        changing.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                        changing.GetAwaiter().GetResult();
                    }
                }
                AssertNativeNameExists(original, false);
                AssertNativeNameExists(replacement, true);
                using var peer = SharedWakeSignal.Open(replacement);
                peer.Prepare();
                entered.Reset();
                map.WaitObserved = (stage, _) => { if (stage == "syscall") entered.Set(); };
                waiting = Task.Run(() => map.WaitWake(map.Load(SharedMemoryLayout.WriterWake), 5000));
                try
                {
                    entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                    peer.Wake();
                    waiting.Wait(TimeSpan.FromSeconds(1)).Should().BeTrue("a replacement peer must wake the live map before timeout");
                }
                finally
                {
                    map.Wake();
                    waiting.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                    waiting.GetAwaiter().GetResult();
                    map.WaitObserved = null;
                }
            }
            finally
            {
                SharedWakeSignal.Retire(original);
                SharedWakeSignal.Retire(replacement);
            }
        }

        [DllImport("libSystem.B.dylib", EntryPoint = "sem_open", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr sem_open(string name, int oflag);
        [DllImport("libSystem.B.dylib", EntryPoint = "sem_open", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr sem_open_create(string name, int oflag, int mode, uint value);
        [DllImport("libSystem.B.dylib", EntryPoint = "sem_open", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr sem_open_arm64(string name, int oflag,
            long x2, long x3, long x4, long x5, long x6, long x7, long mode, long value);
        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes { internal int Length; internal IntPtr Descriptor; internal int Inherit; }
        [DllImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern Microsoft.Win32.SafeHandles.SafeWaitHandle CreateEvent(ref SecurityAttributes attributes, bool manual, bool initial, string name);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
        [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text, uint revision, out IntPtr descriptor, IntPtr size);
        [DllImport("advapi32.dll", EntryPoint = "ConvertSecurityDescriptorToStringSecurityDescriptorW", SetLastError = true)]
        private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptor(IntPtr descriptor, uint revision, uint parts, out IntPtr text, IntPtr length);
        [DllImport("advapi32.dll")]
        private static extern uint GetSecurityInfo(SafeHandle handle, int type, uint parts, IntPtr owner, IntPtr group, out IntPtr dacl, IntPtr sacl, out IntPtr descriptor);
        [DllImport("libSystem.B.dylib", EntryPoint = "sem_close", SetLastError = true)]
        private static extern int sem_close(IntPtr semaphore);
        [DllImport("libSystem.B.dylib", EntryPoint = "sem_trywait", SetLastError = true)]
        private static extern int sem_trywait(IntPtr semaphore);

        private static void VerifyWake(SharedWakeSignal first, SharedWakeSignal peer, Guid authority)
        {
            using var posting = new ManualResetEventSlim();
            using var allowPost = new ManualResetEventSlim();
            using var returned = new ManualResetEventSlim();
            var darwin = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
            if (darwin)
            {
                // Hints from the previous peer wake and its drained timeout post
                // may remain. Start this forced callback interval with no tokens.
                var handle = sem_open(SharedWakeSignal.DarwinName(authority), 0);
                handle.Should().NotBe(new IntPtr(-1));
                try
                {
                    var drained = 0;
                    while (sem_trywait(handle) == 0) (++drained).Should().BeLessThan(16);
                    Marshal.GetLastWin32Error().Should().Be(35, "Darwin EAGAIN proves the hint queue is empty");
                }
                finally { sem_close(handle); }
            }
            peer.NativeWakeStage = stage =>
            {
                if (stage == "native-returned") returned.Set();
                if (stage != "timer-post") return;
                posting.Set();
                allowPost.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            };
            // Windows exercises a real named-event wake well before its timeout.
            // Darwin queues the timeout post, then a peer wake returns sem_wait
            // while the timer still owns the native handle.
            var waiting = Task.Run(() => peer.Wait(darwin ? 1 : 30000));
            try
            {
                if (darwin) posting.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                first.Wake();
                if (darwin)
                {
                    returned.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                    waiting.Wait(TimeSpan.FromMilliseconds(50)).Should().BeFalse(
                        "the queued timer must drain before its owner can close the semaphore");
                }
            }
            finally
            {
                allowPost.Set();
                first.Wake();
                waiting.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                waiting.GetAwaiter().GetResult();
                peer.NativeWakeStage = null;
            }
        }
    }
}
#endif
