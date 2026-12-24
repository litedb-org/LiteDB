using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LiteDB
{
    internal static class SharedMutexFactory
    {
        private const string MutexPrefix = "Global\\";
        private const string MutexSuffix = ".Mutex";

        internal const string UnsupportedNativeAotMessage =
            "Shared and coordinated connections are not supported under Native AOT on Unix because named mutexes do not synchronize across processes. Use a direct connection with exclusive process ownership.";

#if DEBUG || TESTING
        /// <summary>Test switch for the current flow: behave as under Native AOT on Unix.</summary>
        internal static readonly AsyncLocal<bool> SimulateUnixNativeAot = new AsyncLocal<bool>();
#endif

        /// <summary>False under Native AOT on Unix, where a named mutex only excludes threads of this process.</summary>
        internal static bool IsSupported
        {
            get
            {
#if NET8_0_OR_GREATER
                if (OperatingSystem.IsWindows()) return true;
#if DEBUG || TESTING
                if (SimulateUnixNativeAot.Value) return false;
#endif
                return System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported;
#else
                return true;
#endif
            }
        }

        internal static void EnsureSupported()
        {
            if (!IsSupported) throw new PlatformNotSupportedException(UnsupportedNativeAotMessage);
        }

        public static Mutex Create(string name)
        {
            EnsureSupported();
            return CreateFileFenced(name);
        }

        /// <summary>
        /// A named mutex whose cross-process half on Unix is a file lock the caller takes after it
        /// (<c>NativeAdmission.EnterPath</c>). Allowed under Unix Native AOT,
        /// where the mutex itself only excludes threads of this process.
        /// </summary>
        internal static Mutex CreateFileFenced(string name)
        {
            var fullName = MutexPrefix + name + MutexSuffix;

            if (!IsWindows())
            {
                return new Mutex(false, fullName);
            }

            try
            {
                return WindowsMutex.Create(fullName);
            }
            catch (Win32Exception ex)
            {
                throw new PlatformNotSupportedException("Shared mode is not supported because named mutex access control is unavailable on this platform.", ex);
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new PlatformNotSupportedException("Shared mode is not supported because named mutex access control is unavailable on this platform.", ex);
            }
            catch (DllNotFoundException ex)
            {
                throw new PlatformNotSupportedException("Shared mode is not supported because named mutex access control is unavailable on this platform.", ex);
            }
        }

        /// <summary>
        /// Windows: an auto-reset event that every account and session of the machine can use, as the
        /// mutexes here. Null when the system refuses it (an object of that name that denies this
        /// account, a sandbox): events are only hints, so the caller goes on without one.
        /// </summary>
        internal static EventWaitHandle TryCreateEvent(string name)
        {
            try { return WindowsMutex.CreateEvent(MutexPrefix + name); }
            catch (Win32Exception) { return null; }
        }

#if NET6_0_OR_GREATER
        private static bool IsWindows()
        {
            return OperatingSystem.IsWindows();
        }
#else
        private static bool IsWindows()
        {
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        }
#endif

        private static class WindowsMutex
        {
            private const string WorldAccessSecurityDescriptor = "D:(A;;GA;;;WD)";
            private const uint SddlRevision1 = 1;

            public static Mutex Create(string name)
            {
                var handle = WithWorldAccess(attributes =>
                    NativeMethods.CreateMutexEx(ref attributes, name, 0, NativeMethods.MUTEX_ALL_ACCESS));
                var mutex = new Mutex();
                mutex.SafeWaitHandle = handle;
                return mutex;
            }

            public static EventWaitHandle CreateEvent(string name)
            {
                var handle = WithWorldAccess(attributes => NativeMethods.CreateEventEx(ref attributes, name, 0,
                    NativeMethods.SYNCHRONIZE | NativeMethods.EVENT_MODIFY_STATE));
                var result = new EventWaitHandle(false, EventResetMode.AutoReset);
                result.SafeWaitHandle = handle;
                return result;
            }

            private static SafeWaitHandle WithWorldAccess(Func<NativeMethods.SECURITY_ATTRIBUTES, IntPtr> create)
            {
                IntPtr descriptor = IntPtr.Zero;

                try
                {
                    if (!NativeMethods.ConvertStringSecurityDescriptorToSecurityDescriptor(WorldAccessSecurityDescriptor, SddlRevision1, out descriptor, out _))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create security descriptor for a shared object.");
                    }

                    var attributes = new NativeMethods.SECURITY_ATTRIBUTES
                    {
                        nLength = (uint)Marshal.SizeOf<NativeMethods.SECURITY_ATTRIBUTES>(),
                        bInheritHandle = 0,
                        lpSecurityDescriptor = descriptor
                    };

                    var handle = create(attributes);

                    if (handle == IntPtr.Zero || handle == NativeMethods.InvalidHandleValue)
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create a shared object with global access.");
                    }

                    return new SafeWaitHandle(handle, ownsHandle: true);
                }
                finally
                {
                    if (descriptor != IntPtr.Zero)
                    {
                        NativeMethods.LocalFree(descriptor);
                    }
                }
            }
        }

        private static class NativeMethods
        {
            public static readonly IntPtr InvalidHandleValue = new IntPtr(-1);
            public const uint MUTEX_ALL_ACCESS = 0x001F0001;
            public const uint SYNCHRONIZE = 0x00100000;
            public const uint EVENT_MODIFY_STATE = 0x0002;

            [StructLayout(LayoutKind.Sequential)]
            public struct SECURITY_ATTRIBUTES
            {
                public uint nLength;
                public IntPtr lpSecurityDescriptor;
                public int bInheritHandle;
            }

            [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
                string StringSecurityDescriptor,
                uint StringSDRevision,
                out IntPtr SecurityDescriptor,
                out uint SecurityDescriptorSize);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern IntPtr CreateMutexEx(
                ref SECURITY_ATTRIBUTES lpMutexAttributes,
                string lpName,
                uint dwFlags,
                uint dwDesiredAccess);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern IntPtr CreateEventEx(
                ref SECURITY_ATTRIBUTES lpEventAttributes,
                string lpName,
                uint dwFlags,
                uint dwDesiredAccess);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern IntPtr LocalFree(IntPtr hMem);
        }
    }
}
