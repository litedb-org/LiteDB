using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using LiteDB.Engine;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Unix: a file that LiteDB creates beside a database (log, sort file, coordination and lock files) gets
    /// the read and write rights of the data file, so whoever may use the data file may use these too, and
    /// nobody else may read a log. By itself a new file belongs to the account that creates it, with what its
    /// umask leaves: the first account to open a database would lock all others out for good.
    /// Only a file created here is changed, with one exception: a log that is already there can lose rights
    /// (<see cref="Narrow"/>). Windows files inherit the access list of the directory, as the data file does.
    /// </summary>
    internal static partial class DatabaseFileRights
    {
        private const uint Unchanged = uint.MaxValue; // (uid_t)-1
        private const int Regular = 0x8000, Kind = 0xf000;
        private const int OwnerReadWrite = 0x180, Group = 0x38, Others = 7; // 0600, 0070, 0007
        private const int AccessDenied = 13; // EACCES

#if DEBUG || TESTING
        /// <summary>Observer: the file exists and does not have its rights yet (path).</summary>
        [ThreadStatic] internal static Action<string> Created;
        /// <summary>Answers for <see cref="IsReaderOnly"/>: a test has one account, and that owns its files.</summary>
        [ThreadStatic] internal static bool ReaderOnly;
#endif

        /// <summary>What to do when this account may not use a file beside the database.</summary>
        /// <param name="database">The data file, or its coordination file, which has a lock file of its own on macOS.</param>
        internal static string Advice(string database)
        {
            var text = "This account needs the same rights to the files beside a database as to the data file. " +
                "After a change of the rights of the data file, change theirs too";
            if (DatabaseFileIdentity.Windows) return text + ".";
            if (database.EndsWith("-shm", StringComparison.Ordinal)) database = database.Substring(0, database.Length - 4);
            // X: two-file Shared has a directory beside the database.
            text += ", for example: chmod ug=rwX,o= '" + database + "'* '" + FileHelper.GetLogFile(database) + "'";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) text += " '" + Path.Combine(Path.GetDirectoryName(database), ".litedb-admission") + "/'*";
            return text;
        }

        /// <summary>
        /// Creates the file, empty, when it is missing. Best effort: without the right to create it, or
        /// without a data file, nothing happens here and the open that follows creates it or reports the cause.
        /// </summary>
        internal static void Create(string path, string database)
        {
            if (DatabaseFileIdentity.Windows || !DatabaseFileIdentity.PlatformSupported) return;
            if (File.Exists(path)) { AwaitRights(path); return; }
            using var data = OpenData(database);
            if (data.IsInvalid) return;
            var source = Rights.Of(data);
            if ((source.Mode & Kind) != Regular) return;
            // Exclusive, so this never follows a link at the name and never changes a file made by somebody else.
            var bits = source.Mode & 0x1b6 | OwnerReadWrite; // read and write bits, and always those of the owner
            // For its owner alone until it has its final group and access list: until then its group is that of the
            // creator, and with an access list the group bits are a mask and not the rights of the group.
            using var file = Open(path, AdmissionDirectory.CreateNewFlags, OwnerReadWrite);
            if (file.IsInvalid) { AwaitRights(path); return; } // another account can have created it just now
#if DEBUG || TESTING
            Created?.Invoke(path);
#endif
            Apply(file, data, source, bits);
        }

        /// <summary>
        /// Two accounts can open a database for the first time at the same moment. The file that one of them has just
        /// created is closed to the other until it has its rights, so an empty file of this moment gets a short time.
        /// </summary>
        internal static void AwaitRights(string path)
        {
            if (DatabaseFileIdentity.Windows || !DatabaseFileIdentity.PlatformSupported) return;
            var file = new FileInfo(path);
            for (var attempt = 0; attempt < 100; attempt++)
            {
                file.Refresh();
                if (!file.Exists || file.Length != 0 || !IsNew(file)) return;
                using (var handle = Open(path, AdmissionDirectory.ReadOnlyFlags, 0))
                {
                    if (!handle.IsInvalid || Marshal.GetLastWin32Error() != AccessDenied) return;
                }
                Thread.Sleep(5);
            }
        }

        internal static bool IsNew(FileSystemInfo entry) => Math.Abs((DateTime.UtcNow - entry.LastWriteTimeUtc).TotalSeconds) < 2;

        /// <summary>Creates the file, empty and for this account alone, when it is missing. Best effort, as above.</summary>
        internal static void CreatePrivate(string path)
        {
            if (DatabaseFileIdentity.Windows || !DatabaseFileIdentity.PlatformSupported) return;
            using (Open(path, AdmissionDirectory.CreateNewFlags, OwnerReadWrite)) { }
        }

        /// <summary>Gives a file that this process has just created the rights of the data file it will replace.</summary>
        internal static void Copy(string path, string database)
        {
            if (DatabaseFileIdentity.Windows || !DatabaseFileIdentity.PlatformSupported) return;
            using var data = Open(database, AdmissionDirectory.ReadOnlyFlags, 0);
            using var file = Open(path, AdmissionDirectory.ReadOnlyFlags, 0);
            if (data.IsInvalid || file.IsInvalid) return;
            // Opened by its name again: root must not give away what somebody else put at that name meanwhile.
            if ((Rights.Of(file).Mode & Kind) != Regular || AdmissionDirectory.Links(file) != 1) return;
            var source = Rights.Of(data);
            Apply(file, data, source, source.Mode & 0x1ff | OwnerReadWrite);
        }

        /// <summary>
        /// Whether this account may only read the data file, and the file is not its own: then a file that it creates
        /// beside the database, which only its creator is sure to be able to write, would lock out the accounts that write.
        /// </summary>
        internal static bool IsReaderOnly(string database)
        {
            if (DatabaseFileIdentity.Windows || !DatabaseFileIdentity.PlatformSupported) return false;
#if DEBUG || TESTING
            if (ReaderOnly) return true;
#endif
            using (var writable = Open(database, AdmissionDirectory.ReadOnlyFlags | 2, 0))
            {
                if (!writable.IsInvalid || Marshal.GetLastWin32Error() != AccessDenied) return false;
            }
            using var data = Open(database, AdmissionDirectory.ReadOnlyFlags, 0);
            return !data.IsInvalid && Rights.Of(data).Owner != DatabaseUnixNative.Api.EffectiveUser();
        }

        // Best effort throughout: what the system refuses to this account stays as the system made it.
        private static void Apply(SafeFileHandle file, SafeFileHandle data, Rights source, int bits)
        {
            var acl = AdmissionDirectory.ReadAccessAcl(data);
            var hasGroup = GiveTo(file, source);
            if (acl == null || acl.Length > 0)
            {
                // Until the list is there, nobody but the owner gets anything.
                var names = WithNames(acl ?? WithoutNames(source.Mode), source, Rights.Of(file), (bits & 0x49) == 0 ? 6 : 7);
                if (names != null && AdmissionDirectory.WriteAcl(file, names)) return;
            }
            // From here on without names for the owner and the group of the data file: not needed, or no access lists here.
            if (!hasGroup)
            {
                // The group of the new file is not the one of the data file: it gets no more than everybody gets. The
                // group of the data file is part of everybody now, so everybody gets no more than that group. With
                // a list the group bits do not say what that is, so nobody but the owner gets anything.
                var everybody = acl == null ? bits & bits >> 3 & Others : 0;
                bits = bits & ~(Group | Others) | everybody << 3 | everybody;
                acl = null;
            }
            // The group bits of the data file are the mask of its list: until the list is copied, and when it
            // cannot be read or written, nobody but the owner gets anything.
            else if (acl != null) bits = bits & ~(Group | Others);
            // The directory can have a default access list, whose named entries the new file inherited. A wider
            // group mode would be their mask and make them count, so they go first, or nobody gets more.
            if (acl == null && AdmissionDirectory.ReadAccessAcl(file) != null && !AdmissionDirectory.WriteAcl(file, WithoutNames(bits)))
                bits = bits & ~(Group | Others);
            DatabaseUnixNative.Api.ChangeMode(file, bits);
            if (acl != null) AdmissionDirectory.WriteAcl(file, WithOwnerReadWrite(acl));
        }

        // A list is a version (4 bytes), then 8 bytes per entry: tag, permissions, id. The creator of a file opens
        // it for reading and writing right after this, also when the owner of the data file may only read that.
        private static byte[] WithOwnerReadWrite(byte[] acl)
        {
            var copy = (byte[])acl.Clone();
            for (var entry = 4; entry + 8 <= copy.Length; entry += 8)
            {
                if (BitConverter.ToUInt16(copy, entry) == 0x01) copy[entry + 2] |= 6; // ACL_USER_OBJ
            }
            return copy;
        }

        // The system stores a list with only these three entries as plain mode bits.
        private static byte[] WithoutNames(int bits) => new byte[]
        {
            2, 0, 0, 0,
            0x01, 0, (byte)(bits >> 6 & 7), 0, 0xff, 0xff, 0xff, 0xff, // ACL_USER_OBJ
            0x04, 0, (byte)(bits >> 3 & 7), 0, 0xff, 0xff, 0xff, 0xff, // ACL_GROUP_OBJ
            0x20, 0, (byte)(bits & 7), 0, 0xff, 0xff, 0xff, 0xff,      // ACL_OTHER
        };

        /// <summary>
        /// Root: a file or directory just created gets the owner and group of the other one. Any other account
        /// may only hand it to a group that it is a member of.
        /// </summary>
        internal static void GiveToOwnerOf(SafeFileHandle created, SafeFileHandle other) => GiveTo(created, Rights.Of(other));

        // Whether it has the group now.
        private static bool GiveTo(SafeFileHandle created, Rights source)
        {
            var target = Rights.Of(created);
            if (target.Owner == source.Owner && target.Group == source.Group) return true;
            var api = DatabaseUnixNative.Api;
            api.ChangeOwner(created, api.EffectiveUser() == 0 ? source.Owner : Unchanged, source.Group);
            return Rights.Of(created).Group == source.Group;
        }

        // A rebuild that was cut off can leave no data file, only its marker, which has the same rights.
        private static SafeFileHandle OpenData(string database)
        {
            var data = Open(database, AdmissionDirectory.ReadOnlyFlags, 0);
            if (!data.IsInvalid || File.Exists(database)) return data;
            data.Dispose();
            return Open(RebuildRecovery.GetMarkerFilename(database), AdmissionDirectory.ReadOnlyFlags, 0);
        }

        private static SafeFileHandle Open(string path, int flags, int mode) =>
            new SafeFileHandle((IntPtr)DatabaseUnixNative.Api.Open(path, flags, mode), true);

        private struct Rights
        {
            internal int Mode;
            internal uint Owner, Group;

            internal static Rights Of(SafeFileHandle handle)
            {
                var stat = new byte[256];
                if (DatabaseUnixNative.Stat(handle, stat) != 0) throw DatabaseFileLock.Error("Reading the rights of a database file");
                return new Rights { Mode = DatabaseUnixNative.StatMode(stat), Owner = DatabaseUnixNative.StatOwner(stat), Group = DatabaseUnixNative.StatGroup(stat) };
            }
        }
    }
}
