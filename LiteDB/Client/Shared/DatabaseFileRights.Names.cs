using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Client.Shared
{
    internal static partial class DatabaseFileRights
    {
        /// <summary>
        /// The access list with which a file of another owner or group gives every account what the data file gives it:
        /// it names the owner and the group of the data file. Without them the owner could lose the database, because
        /// a second account created a file beside it or rebuilt it. Null when mode bits say the same.
        /// </summary>
        /// <param name="limit">The list of the data file, or its mode bits as a list.</param>
        /// <param name="permissions">The permissions to keep: read and write, for a replacement of the data file all.</param>
        /// <param name="own">What the owner of the new file always gets.</param>
        private static byte[] WithNames(byte[] limit, Rights source, Rights target, int permissions, int own = 6)
        {
            // What every account gets needs no name, for example with mode 0666.
            var owner = target.Owner != source.Owner && (Granted(limit, UserObject) & permissions & ~Everybody(limit)) != 0;
            return owner || target.Group != source.Group ? WithNames(limit, source, target, permissions, owner, target.Group != source.Group, own) : null;
        }

        /// <summary>
        /// The same for the admission directory and its lock files, which have the rights of the directory above. True
        /// when the list was needed and written.
        /// </summary>
        /// <param name="permissions">What the others keep of the rights to the other directory.</param>
        /// <param name="own">What the creator always gets.</param>
        internal static bool NameOwnerOf(SafeFileHandle created, SafeFileHandle other, int permissions, int own)
        {
            var limit = AdmissionDirectory.ReadAccessAcl(other);
            if (limit?.Length == 0) return false; // it could not be read
            var source = Rights.Of(other);
            var names = WithNames(limit ?? WithoutNames(source.Mode), source, Rights.Of(created), permissions, own);
            return names != null && AdmissionDirectory.WriteAcl(created, names);
        }

        // What an account that is not named has, whatever its groups are.
        private static int Everybody(byte[] list)
        {
            var granted = Granted(list, Other);
            for (var entry = 4; entry + 8 <= list.Length; entry += 8)
            {
                var tag = BitConverter.ToUInt16(list, entry);
                if (tag == GroupObject || tag == NamedGroup) granted &= Granted(list, tag, BitConverter.ToUInt32(list, entry + 4));
            }
            return granted;
        }

        private static byte[] WithNames(byte[] limit, Rights source, Rights target, int permissions, bool owner, bool group, int creator = 6)
        {
            var users = new SortedDictionary<uint, int>();
            var groups = new SortedDictionary<uint, int>();
            for (var entry = 4; entry + 8 <= limit.Length; entry += 8)
            {
                var tag = BitConverter.ToUInt16(limit, entry);
                var id = BitConverter.ToUInt32(limit, entry + 4);
                if (tag == NamedUser) users[id] = Granted(limit, tag, id) & permissions;
                if (tag == NamedGroup) groups[id] = Granted(limit, tag, id) & permissions;
            }
            // The entry of the owner decides for the owner of a file, also on the data file.
            if (owner) users[source.Owner] = Granted(limit, UserObject) & permissions;
            else users.Remove(source.Owner);
            users.Remove(target.Owner);

            var own = Granted(limit, GroupObject) & permissions;
            if (target.Group != source.Group)
            {
                // To the data file, the group of the new file is one that it names, or everybody. An account can be in
                // several groups and gets what any of them has, so here everybody gets no more than each group.
                if (!groups.TryGetValue(target.Group, out var other)) other = Everybody(limit) & permissions;
                // It can be both named and the group of the data file.
                if (group) groups[source.Group] = own | (groups.TryGetValue(source.Group, out var named) ? named : 0);
                own = other;
            }

            var list = new List<byte> { 2, 0, 0, 0 };
            void Add(int tag, int granted, uint id = uint.MaxValue)
            {
                list.AddRange(new byte[] { (byte)tag, 0, (byte)granted, 0 });
                list.AddRange(BitConverter.GetBytes(id));
            }
            Add(UserObject, Granted(limit, UserObject) & permissions | creator);
            foreach (var user in users) Add(NamedUser, user.Value, user.Key);
            Add(GroupObject, own);
            foreach (var entry in groups) Add(NamedGroup, entry.Value, entry.Key);
            // Only a list with names has a mask. It grants all that the entries grant.
            if (users.Count + groups.Count > 0) Add(Mask, users.Values.Concat(groups.Values).Aggregate(own, (x, y) => x | y));
            Add(Other, Granted(limit, Other) & permissions);
            return list.ToArray();
        }
    }
}
