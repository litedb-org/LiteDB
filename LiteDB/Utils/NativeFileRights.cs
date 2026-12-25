using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LiteDB
{
    /// <summary>
    /// The C library calls that read and set the owner, group, mode and access list of an open file, from the
    /// library that <see cref="NativeLibc"/> resolved. Null on a platform whose struct stat is not described here:
    /// Linux on x64, arm64 and arm, and macOS on x64 and arm64 are.
    /// </summary>
    internal sealed class NativeFileRights
    {
        internal delegate int OpenCall(string path, int flags, int mode);
        internal delegate int ChangeModeCall(SafeFileHandle handle, int mode);
        internal delegate int ChangeOwnerCall(SafeFileHandle handle, uint owner, uint group);
        internal delegate IntPtr GetAttributeCall(SafeFileHandle handle, string name, byte[] value, UIntPtr size);
        internal delegate int SetAttributeCall(SafeFileHandle handle, string name, byte[] value, UIntPtr size, int flags);
        private delegate int StatCall(SafeFileHandle handle, byte[] data);
        private delegate int VersionedStatCall(int version, SafeFileHandle handle, byte[] data);
        private delegate int StackOpenCall(string path, int flags, long x2, long x3, long x4, long x5, long x6, long x7, int mode);

        private const string AccessAcl = "system.posix_acl_access";

        private static readonly bool _darwin = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        private static readonly bool _arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        private static readonly bool _arm32 = RuntimeInformation.ProcessArchitecture == Architecture.Arm;
        private static readonly Lazy<NativeFileRights> _api = new Lazy<NativeFileRights>(Resolve);

        private OpenCall _open;
        private StatCall[] _stat;
        private GetAttributeCall _getAttribute;
        private SetAttributeCall _setAttribute;

        /// <summary>Null when this platform is not supported.</summary>
        internal static NativeFileRights Api => _api.Value;

        internal ChangeModeCall ChangeMode { get; private set; }
        internal ChangeOwnerCall ChangeOwner { get; private set; }
        internal Func<uint> EffectiveUser { get; private set; }

        /// <summary>Opens an existing file for reading, through a link as the engine does, without waiting for a FIFO.</summary>
        internal SafeFileHandle OpenExisting(string path) => this.Open(path, CommonFlags, 0);

        /// <summary>Creates a file that is not there (O_EXCL, which never follows a link) for reading and writing.</summary>
        internal SafeFileHandle CreateNew(string path, int mode) =>
            this.Open(path, CommonFlags | 2 | (_darwin ? 0x200 | 0x800 : 0x40 | 0x80), mode);

        private SafeFileHandle Open(string path, int flags, int mode) => new SafeFileHandle((IntPtr)_open(path, flags, mode), true);

        // O_CLOEXEC | O_NONBLOCK; 32-bit ARM also needs O_LARGEFILE to open a file over 2 GiB.
        private static int CommonFlags => _darwin ? 0x1000004 :
            0x80800 | (_arm32 ? 0x20000 : 0);

        /// <summary>Type and permission bits, owner and group of an open file; false when it cannot be read.</summary>
        internal bool TryStat(SafeFileHandle handle, out int mode, out uint owner, out uint group)
        {
            var stat = new byte[256];
            mode = 0;
            owner = group = 0;
            if (this.Stat(handle, stat) != 0) return false;
            // Darwin (64-bit inode): st_mode u16 4, st_uid 16, st_gid 20. Linux x64: st_mode 24, st_uid 28, st_gid 32.
            // Linux arm64 stat and arm stat64: st_mode 16, st_nlink 20, st_uid 24, st_gid 28.
            var arm = _arm64 || _arm32;
            mode = _darwin ? BitConverter.ToUInt16(stat, 4) : BitConverter.ToInt32(stat, arm ? 16 : 24);
            owner = BitConverter.ToUInt32(stat, _darwin ? 16 : arm ? 24 : 28);
            group = BitConverter.ToUInt32(stat, _darwin ? 20 : arm ? 28 : 32);
            return true;
        }

        // glibc before 2.33 exports only the versioned names; musl has only the plain one.
        private int Stat(SafeFileHandle handle, byte[] data)
        {
            foreach (var call in _stat)
            {
                try { return call(handle, data); }
                catch (EntryPointNotFoundException) { }
            }
            return -1;
        }

        /// <summary>
        /// The POSIX access list of an open file (Linux). Null when it only has mode bits. Empty when there
        /// may be one that could not be read, or that changed meanwhile.
        /// </summary>
        internal byte[] ReadAccessList(SafeFileHandle handle)
        {
            if (_getAttribute == null) return null;
            var size = (long)_getAttribute(handle, AccessAcl, null, UIntPtr.Zero);
            if (size < 0)
            {
                var errno = Marshal.GetLastWin32Error();
                return errno == 61 || errno == 95 || errno == 38 ? null : new byte[0]; // ENODATA, EOPNOTSUPP, ENOSYS
            }
            if (size <= 4) return null; // no entries
            var value = new byte[size];
            return (long)_getAttribute(handle, AccessAcl, value, (UIntPtr)value.Length) == size ? value : new byte[0];
        }

        internal bool WriteAccessList(SafeFileHandle handle, byte[] list) =>
            _setAttribute != null && _setAttribute(handle, AccessAcl, list, (UIntPtr)list.Length, 0) == 0;

        private static NativeFileRights Resolve()
        {
            var x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
            if (_darwin ? !x64 && !_arm64 : !RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || !x64 && !_arm64 && !_arm32) return null;
            var library = NativeLibc.LibraryName;
            if (_darwin)
            {
                switch (library)
                {
                    case "libc": return Darwin(x64, Generic.Open, Generic.OpenStack, Generic.Stat, Generic.StatInode64, Generic.ChangeMode, Generic.ChangeOwner, Generic.EffectiveUser);
                    case "/usr/lib/libSystem.B.dylib": return Darwin(x64, LibSystem.Open, LibSystem.OpenStack, LibSystem.Stat, LibSystem.StatInode64, LibSystem.ChangeMode, LibSystem.ChangeOwner, LibSystem.EffectiveUser);
                    default: return null;
                }
            }
            // 32-bit ARM: glibc's plain fstat fills another layout, so the name must tell which library it is.
            if (_arm32 && library != "libc.so.6") return null;
            switch (library)
            {
                case "libc":
                    return Linux(Generic.Open, Generic.ChangeMode, Generic.ChangeOwner, Generic.EffectiveUser, Generic.GetAttribute, Generic.SetAttribute,
                        Generic.Stat, (handle, data) => Generic.VersionedStat(_arm64 ? 0 : 1, handle, data));
                case "libc.so.6":
                    return Linux(Glibc.Open, Glibc.ChangeMode, Glibc.ChangeOwner, Glibc.EffectiveUser, Glibc.GetAttribute, Glibc.SetAttribute, _arm32
                        ? new StatCall[] { Glibc.Stat64, (handle, data) => Glibc.VersionedStat64(3, handle, data), Glibc.Stat }
                        : new StatCall[] { Glibc.Stat, (handle, data) => Glibc.VersionedStat(_arm64 ? 0 : 1, handle, data) });
                case "libc.musl-x86_64.so.1":
                    return Linux(MuslX64.Open, MuslX64.ChangeMode, MuslX64.ChangeOwner, MuslX64.EffectiveUser, MuslX64.GetAttribute, MuslX64.SetAttribute, MuslX64.Stat);
                case "libc.musl-aarch64.so.1":
                    return Linux(MuslArm64.Open, MuslArm64.ChangeMode, MuslArm64.ChangeOwner, MuslArm64.EffectiveUser, MuslArm64.GetAttribute, MuslArm64.SetAttribute, MuslArm64.Stat);
                default:
                    return null;
            }
        }

        private static NativeFileRights Linux(OpenCall open, ChangeModeCall changeMode, ChangeOwnerCall changeOwner, Func<uint> effectiveUser,
            GetAttributeCall getAttribute, SetAttributeCall setAttribute, params StatCall[] stat) => new NativeFileRights
        {
            _open = open, _stat = stat, _getAttribute = getAttribute, _setAttribute = setAttribute,
            ChangeMode = changeMode, ChangeOwner = changeOwner, EffectiveUser = effectiveUser,
        };

        // open is variadic, and Apple's arm64 ABI passes variadic arguments on the stack: the padding occupies the
        // remaining argument registers. On x64 the plain fstat still fills the old layout with a 32-bit inode.
        private static NativeFileRights Darwin(bool x64, OpenCall open, StackOpenCall stackOpen, StatCall stat, StatCall statInode64,
            ChangeModeCall changeMode, ChangeOwnerCall changeOwner, Func<uint> effectiveUser) => new NativeFileRights
        {
            _open = x64 ? open : (path, flags, mode) => stackOpen(path, flags, 0, 0, 0, 0, 0, 0, mode),
            _stat = new[] { x64 ? statInode64 : stat },
            ChangeMode = changeMode, ChangeOwner = changeOwner, EffectiveUser = effectiveUser,
        };

        private static class Generic
        {
            [DllImport("libc", EntryPoint = "open", SetLastError = true)] internal static extern int Open(string path, int flags, int mode);
            [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)] internal static extern int ChangeMode(SafeFileHandle handle, int mode);
            [DllImport("libc", EntryPoint = "fchown", SetLastError = true)] internal static extern int ChangeOwner(SafeFileHandle handle, uint owner, uint group);
            [DllImport("libc", EntryPoint = "geteuid")] internal static extern uint EffectiveUser();
            [DllImport("libc", EntryPoint = "fstat", SetLastError = true)] internal static extern int Stat(SafeFileHandle handle, [Out] byte[] data);
            [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)] internal static extern int StatInode64(SafeFileHandle handle, [Out] byte[] data);
            [DllImport("libc", EntryPoint = "open", SetLastError = true)] internal static extern int OpenStack(string path, int flags, long x2, long x3, long x4, long x5, long x6, long x7, int mode);
            [DllImport("libc", EntryPoint = "__fxstat", SetLastError = true)] internal static extern int VersionedStat(int version, SafeFileHandle handle, [Out] byte[] data);
            [DllImport("libc", EntryPoint = "fgetxattr", SetLastError = true)] internal static extern IntPtr GetAttribute(SafeFileHandle handle, string name, [Out] byte[] value, UIntPtr size);
            [DllImport("libc", EntryPoint = "fsetxattr", SetLastError = true)] internal static extern int SetAttribute(SafeFileHandle handle, string name, byte[] value, UIntPtr size, int flags);
        }

        private static class Glibc
        {
            [DllImport("libc.so.6", EntryPoint = "open", SetLastError = true)] internal static extern int Open(string path, int flags, int mode);
            [DllImport("libc.so.6", EntryPoint = "fchmod", SetLastError = true)] internal static extern int ChangeMode(SafeFileHandle handle, int mode);
            [DllImport("libc.so.6", EntryPoint = "fchown", SetLastError = true)] internal static extern int ChangeOwner(SafeFileHandle handle, uint owner, uint group);
            [DllImport("libc.so.6", EntryPoint = "geteuid")] internal static extern uint EffectiveUser();
            [DllImport("libc.so.6", EntryPoint = "fstat", SetLastError = true)] internal static extern int Stat(SafeFileHandle handle, [Out] byte[] data);
            [DllImport("libc.so.6", EntryPoint = "__fxstat", SetLastError = true)] internal static extern int VersionedStat(int version, SafeFileHandle handle, [Out] byte[] data);
            [DllImport("libc.so.6", EntryPoint = "fstat64", SetLastError = true)] internal static extern int Stat64(SafeFileHandle handle, [Out] byte[] data);
            [DllImport("libc.so.6", EntryPoint = "__fxstat64", SetLastError = true)] internal static extern int VersionedStat64(int version, SafeFileHandle handle, [Out] byte[] data);
            [DllImport("libc.so.6", EntryPoint = "fgetxattr", SetLastError = true)] internal static extern IntPtr GetAttribute(SafeFileHandle handle, string name, [Out] byte[] value, UIntPtr size);
            [DllImport("libc.so.6", EntryPoint = "fsetxattr", SetLastError = true)] internal static extern int SetAttribute(SafeFileHandle handle, string name, byte[] value, UIntPtr size, int flags);
        }

        private static class LibSystem
        {
            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "open", SetLastError = true)] internal static extern int Open(string path, int flags, int mode);
            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fchmod", SetLastError = true)] internal static extern int ChangeMode(SafeFileHandle handle, int mode);
            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fchown", SetLastError = true)] internal static extern int ChangeOwner(SafeFileHandle handle, uint owner, uint group);
            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "geteuid")] internal static extern uint EffectiveUser();
            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fstat", SetLastError = true)] internal static extern int Stat(SafeFileHandle handle, [Out] byte[] data);
            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fstat$INODE64", SetLastError = true)] internal static extern int StatInode64(SafeFileHandle handle, [Out] byte[] data);
            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "open", SetLastError = true)] internal static extern int OpenStack(string path, int flags, long x2, long x3, long x4, long x5, long x6, long x7, int mode);
        }

        private static class MuslX64
        {
            [DllImport("libc.musl-x86_64.so.1", EntryPoint = "open", SetLastError = true)] internal static extern int Open(string path, int flags, int mode);
            [DllImport("libc.musl-x86_64.so.1", EntryPoint = "fchmod", SetLastError = true)] internal static extern int ChangeMode(SafeFileHandle handle, int mode);
            [DllImport("libc.musl-x86_64.so.1", EntryPoint = "fchown", SetLastError = true)] internal static extern int ChangeOwner(SafeFileHandle handle, uint owner, uint group);
            [DllImport("libc.musl-x86_64.so.1", EntryPoint = "geteuid")] internal static extern uint EffectiveUser();
            [DllImport("libc.musl-x86_64.so.1", EntryPoint = "fstat", SetLastError = true)] internal static extern int Stat(SafeFileHandle handle, [Out] byte[] data);
            [DllImport("libc.musl-x86_64.so.1", EntryPoint = "fgetxattr", SetLastError = true)] internal static extern IntPtr GetAttribute(SafeFileHandle handle, string name, [Out] byte[] value, UIntPtr size);
            [DllImport("libc.musl-x86_64.so.1", EntryPoint = "fsetxattr", SetLastError = true)] internal static extern int SetAttribute(SafeFileHandle handle, string name, byte[] value, UIntPtr size, int flags);
        }

        private static class MuslArm64
        {
            [DllImport("libc.musl-aarch64.so.1", EntryPoint = "open", SetLastError = true)] internal static extern int Open(string path, int flags, int mode);
            [DllImport("libc.musl-aarch64.so.1", EntryPoint = "fchmod", SetLastError = true)] internal static extern int ChangeMode(SafeFileHandle handle, int mode);
            [DllImport("libc.musl-aarch64.so.1", EntryPoint = "fchown", SetLastError = true)] internal static extern int ChangeOwner(SafeFileHandle handle, uint owner, uint group);
            [DllImport("libc.musl-aarch64.so.1", EntryPoint = "geteuid")] internal static extern uint EffectiveUser();
            [DllImport("libc.musl-aarch64.so.1", EntryPoint = "fstat", SetLastError = true)] internal static extern int Stat(SafeFileHandle handle, [Out] byte[] data);
            [DllImport("libc.musl-aarch64.so.1", EntryPoint = "fgetxattr", SetLastError = true)] internal static extern IntPtr GetAttribute(SafeFileHandle handle, string name, [Out] byte[] value, UIntPtr size);
            [DllImport("libc.musl-aarch64.so.1", EntryPoint = "fsetxattr", SetLastError = true)] internal static extern int SetAttribute(SafeFileHandle handle, string name, byte[] value, UIntPtr size, int flags);
        }
    }
}
