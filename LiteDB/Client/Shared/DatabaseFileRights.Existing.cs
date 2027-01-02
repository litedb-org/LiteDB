using System;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Client.Shared
{
    internal static partial class DatabaseFileRights
    {
        // Tags of an access list. A list is a version (4 bytes), then 8 bytes per entry: tag, permissions, id.
        private const int UserObject = 0x01, NamedUser = 0x02, GroupObject = 0x04, NamedGroup = 0x08, Mask = 0x10, Other = 0x20;

        /// <summary>
        /// Takes from a log that is already there what it grants beyond the data file. 5.x left the log to the
        /// umask, so beside a data file of mode 0600 it can be readable for everybody. Nobody but its owner keeps
        /// more than the data file grants, and nobody gets a right on the log that they did not have, except the
        /// owner of the data file when root hands the log over. Best effort: only the owner of the log and root
        /// may change it. For everybody else the log stays as it is, and the database opens as before.
        /// </summary>
        internal static void Narrow(string path, string database)
        {
            if (DatabaseFileIdentity.Windows || !DatabaseFileIdentity.PlatformSupported) return;
            // Never through a link: whoever may write to the directory could point it at a file of somebody else.
            using var file = Open(path, AdmissionDirectory.ReadOnlyFlags, 0);
            if (file.IsInvalid) return;
            using var data = Open(database, AdmissionDirectory.ReadOnlyFlags, 0);
            if (data.IsInvalid) return;
            Rights target = Rights.Of(file), source = Rights.Of(data);
            if ((target.Mode & Kind) != Regular || (source.Mode & Kind) != Regular || AdmissionDirectory.Links(file) != 1) return;

            byte[] list = AdmissionDirectory.ReadAccessAcl(file), limit = AdmissionDirectory.ReadAccessAcl(data);
            if (list?.Length == 0 || limit?.Length == 0)
            {
                // A list that cannot be read may name anybody. Mode bits without group and others switch it off.
                DatabaseUnixNative.Api.ChangeMode(file, target.Mode & 0x1c0);
                return;
            }
            var extended = list != null;
            list = list ?? WithoutNames(target.Mode);
            limit = limit ?? WithoutNames(source.Mode);
            // A file that v6 created can name the owner and the group of the data file (WithNames). Such names are not
            // too much. A log without them gets none: what these accounts could do with it is not known here.
            bool sameOwner = target.Owner == source.Owner || Has(list, NamedUser, source.Owner);
            bool sameGroup = target.Group == source.Group || Has(list, NamedGroup, source.Group);
            if (target.Owner != source.Owner && sameOwner || target.Group != source.Group && sameGroup)
                limit = WithNames(limit, source, target, 7, target.Owner != source.Owner && sameOwner, target.Group != source.Group && sameGroup);
            var everybody = Granted(list, Other);
            // Another group: its accounts are everybody to the data file, and those of the data file's group are
            // everybody to the log. So each of them gets no more than the data file gives both, as in Apply.
            var shared = sameGroup ? 7 : Granted(limit, GroupObject) & Granted(limit, Other);
            var narrowed = Limit(list, limit, Granted(list, GroupObject) & (sameGroup ? Granted(limit, GroupObject) : shared), everybody & shared);
            if (Same(list, narrowed)) return;
            Write(file, narrowed, extended);
            if (sameGroup && sameOwner) return;

            // The accounts of the data file read such a log through the rights of everybody, which are gone now.
            // Its group gets those back, never more. Root also returns the log to the owner of the data file, but
            // only a log that this owner could read before: another file moved to this name must not be given away.
            var api = DatabaseUnixNative.Api;
            var owner = api.EffectiveUser() == 0 && (everybody & 4) != 0 ? source.Owner : Unchanged;
            api.ChangeOwner(file, owner, source.Group);
            if (!sameGroup && Rights.Of(file).Group == source.Group) Write(file, Limit(list, limit, everybody & Granted(limit, GroupObject), everybody), extended);
        }

        /// <summary>
        /// The entries of the data file's list, each with no more than the log grants now. Entries that only
        /// the log has are gone: those accounts get what the data file gives them through its group or as others.
        /// </summary>
        private static byte[] Limit(byte[] list, byte[] limit, int group, int others)
        {
            var result = (byte[])limit.Clone();
            for (var entry = 4; entry + 8 <= result.Length; entry += 8)
            {
                var tag = BitConverter.ToUInt16(result, entry);
                var id = BitConverter.ToUInt32(result, entry + 4);
                if (tag == Mask) continue;
                var granted = Granted(limit, tag, id);
                if (tag == UserObject) granted = Granted(list, tag); // the owner can change them at any time
                else if (tag == GroupObject) granted = group;
                else if (tag == Other) granted &= others;
                else granted &= Has(list, tag, id) ? Granted(list, tag, id) : Granted(list, Other);
                result[entry + 2] = (byte)granted;
                result[entry + 3] = 0;
            }
            return result;
        }

        private static bool Has(byte[] list, int tag, uint id) => Find(list, tag, id) >= 0;

        // What an entry really grants: the mask limits all but the owner and others.
        private static int Granted(byte[] list, int tag, uint id = uint.MaxValue)
        {
            var entry = Find(list, tag, id);
            if (entry < 0) return 0;
            var permissions = list[entry + 2] & 7;
            var mask = tag == UserObject || tag == Other ? -1 : Find(list, Mask, uint.MaxValue);
            return mask < 0 ? permissions : permissions & list[mask + 2];
        }

        private static int Find(byte[] list, int tag, uint id)
        {
            for (var entry = 4; entry + 8 <= list.Length; entry += 8)
            {
                if (BitConverter.ToUInt16(list, entry) == tag &&
                    (tag != NamedUser && tag != NamedGroup || BitConverter.ToUInt32(list, entry + 4) == id)) return entry;
            }
            return -1;
        }

        private static bool Same(byte[] left, byte[] right) => left.AsSpan().SequenceEqual(right);

        private static void Write(SafeFileHandle file, byte[] list, bool extended)
        {
            var bits = Granted(list, UserObject) << 6;
            // Without names the mode bits are the whole list, also where there are no access lists at all.
            if (!extended && list.Length == 4 + 3 * 8) bits |= Granted(list, GroupObject) << 3 | Granted(list, Other);
            else if (AdmissionDirectory.WriteAcl(file, list)) return;
            DatabaseUnixNative.Api.ChangeMode(file, bits);
        }
    }
}
