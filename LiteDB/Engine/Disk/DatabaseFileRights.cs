using System;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Engine
{
    /// <summary>
    /// Unix: a file that LiteDB creates beside a database and that holds its documents (log, sort file, rebuilt
    /// data file) gets the read and write bits, the group and the access list of the data file. By itself a new
    /// file has the group of the account that creates it and what its umask leaves: usually everybody may read it,
    /// also beside a data file that only its owner may read.
    /// Only a file created here is changed, never one that is already there. Windows files inherit the access
    /// list of the directory, as the data file does.
    /// </summary>
    internal static class DatabaseFileRights
    {
        private const uint Unchanged = uint.MaxValue; // (uid_t)-1
        private const int Regular = 0x8000, Kind = 0xf000;
        private const int ReadWrite = 0x1b6, OwnerReadWrite = 0x180, Others = 7; // 0666, 0600, 0007

#if DEBUG || TESTING
        /// <summary>Observer: the file exists and does not have its final rights yet (path).</summary>
        [ThreadStatic] internal static Action<string> Created;
#endif

        /// <summary>
        /// Creates the file, empty, when it is missing. Best effort: without the right to create it, without a
        /// data file, or on a platform without the native calls, nothing happens here and the open that follows
        /// creates it or reports the cause.
        /// </summary>
        internal static void Create(string path, string database)
        {
            if (Path.DirectorySeparatorChar == '\\' || File.Exists(path)) return;
            var api = NativeFileRights.Api;
            if (api == null) return;

            using (var data = api.OpenExisting(database))
            {
                if (data.IsInvalid || !api.TryStat(data, out var mode, out var owner, out var group) || (mode & Kind) != Regular) return;

                // The owner always reads and writes: the engine opens the file for that right after this.
                var bits = mode & ReadWrite | OwnerReadWrite;
                var list = api.ReadAccessList(data);
                // With an access list the group bits are its mask, not the rights of the group. Until the list is
                // copied, and when it cannot be, the file belongs to its owner alone.
                if (list != null) bits = OwnerReadWrite;

                // Exclusive: never follows a link at the name, never changes a file made by somebody else.
                using (var file = api.CreateNew(path, OwnerReadWrite))
                {
                    if (file.IsInvalid) return;
#if DEBUG || TESTING
                    Created?.Invoke(path);
#endif
                    if (!GiveTo(api, file, owner, group))
                    {
                        // Its group is not the one of the data file: that group gets no more than everybody gets. The
                        // group of the data file is part of everybody now, so everybody gets no more than that group.
                        var everybody = bits & bits >> 3 & Others;
                        bits = bits & OwnerReadWrite | everybody << 3 | everybody;
                        list = null;
                    }
                    // The directory can have a default access list, whose named entries the new file inherited. A
                    // wider group mode would be their mask and make them count, so they go first, or nobody gets more.
                    if (list == null && api.ReadAccessList(file) != null && !api.WriteAccessList(file, WithoutNames(bits))) bits = OwnerReadWrite;
                    api.ChangeMode(file, bits);
                    if (list != null && list.Length > 0) api.WriteAccessList(file, WithOwnerReadWrite(list));
                }
            }
        }

        // A list is a version (4 bytes), then 8 bytes per entry: tag, permissions, id.
        private static byte[] WithOwnerReadWrite(byte[] list)
        {
            var copy = (byte[])list.Clone();
            for (var entry = 4; entry + 8 <= copy.Length; entry += 8)
            {
                if (BitConverter.ToUInt16(copy, entry) == 0x01) copy[entry + 2] |= 6; // ACL_USER_OBJ
            }
            return copy;
        }

        // The system stores a list with only these three entries as plain mode bits.
        private static byte[] WithoutNames(int bits)
        {
            return new byte[] { 2, 0, 0, 0,
                0x01, 0, (byte)(bits >> 6 & 7), 0, 0xff, 0xff, 0xff, 0xff,  // ACL_USER_OBJ
                0x04, 0, (byte)(bits >> 3 & 7), 0, 0xff, 0xff, 0xff, 0xff,  // ACL_GROUP_OBJ
                0x20, 0, (byte)(bits & 7), 0, 0xff, 0xff, 0xff, 0xff };     // ACL_OTHER
        }

        // Root hands the file to the owner of the data file; any other account may only choose one of its groups.
        // True when the file has the group now.
        private static bool GiveTo(NativeFileRights api, SafeFileHandle file, uint owner, uint group)
        {
            api.ChangeOwner(file, api.EffectiveUser() == 0 ? owner : Unchanged, group);
            return api.TryStat(file, out _, out _, out var actual) && actual == group;
        }
    }
}
