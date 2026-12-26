using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// DatabaseVolumePolicy.Classify: every local kernel file system is native; network, virtual and unknown
    /// storage is not (D-23, docs/storage-support.md).
    /// </summary>
    public class StorageClassification_Tests
    {
        [Theory]
        [InlineData(0xef53u, "Native", "ext4")]
        [InlineData(0x58465342u, "Native", "xfs")]
        [InlineData(0x9123683eu, "Native", "btrfs")]
        [InlineData(0x01021994u, "Native", "tmpfs")]
        [InlineData(0x794c7630u, "Native", "overlay")]
        [InlineData(0x65735546u, "Virtual", "fuse")]
        [InlineData(0x01021997u, "Virtual", "9p")]
        [InlineData(0x786f4256u, "Virtual", "vboxsf")]
        [InlineData(0x6969u, "Network", "nfs")]
        [InlineData(0xff534d42u, "Network", "cifs")]
        [InlineData(0xfe534d42u, "Network", "smb2")]
        [InlineData(0x01161970u, "Network", "gfs2")]
        public void Linux_file_system_types(uint type, string expected, string name)
        {
            var volume = DatabaseVolumePolicy.ClassifyLinuxType(type);
            volume.Class.ToString().Should().Be(expected);
            volume.FileSystem.Should().Be(name);
        }

        // Local file systems known by their magic need neither mountinfo nor /sys (sandboxes may hide both).
        [Theory]
        [InlineData(0x4d44u, "vfat")]
        [InlineData(0x2011bab0u, "exfat")]
        [InlineData(0xf2f52010u, "f2fs")]
        [InlineData(0x7366746eu, "ntfs3")]
        [InlineData(0x2fc12fc1u, "zfs")]
        [InlineData(0xca451a4eu, "bcachefs")]
        [InlineData(0x3153464au, "jfs")]
        [InlineData(0x15013346u, "udf")]
        [InlineData(0x73717368u, "squashfs")]
        [InlineData(0xe0f5e1e2u, "erofs")]
        [InlineData(0x858458f6u, "ramfs")]
        public void Local_linux_types_are_native_without_the_mount_table(uint type, string name)
        {
            var volume = DatabaseVolumePolicy.ClassifyLinuxType(type);
            volume.Class.Should().Be(StorageClass.Native);
            volume.FileSystem.Should().Be(name);
        }

        [Fact]
        public void Linux_types_outside_the_known_set_are_decided_by_the_mount()
        {
            DatabaseVolumePolicy.ClassifyLinuxType(0x1234).Should().BeNull();
            DatabaseVolumePolicy.ClassifyLinuxType(0x6a656a63).Should().BeNull(); // virtiofs: mountinfo says so
        }

        [Theory]
        [InlineData("exfat", 0x2011bab0u, true, "Native")]
        [InlineData("vfat", 0x4d44u, true, "Native")]
        [InlineData("f2fs", 0xf2f52010u, true, "Native")]
        [InlineData("ntfs3", 0x7366746eu, true, "Native")]
        [InlineData("zfs", 0x2fc12fc1u, false, "Native")]
        [InlineData("zfs", 0x1234u, false, "Unknown")]
        [InlineData("fuseblk", 0x65735546u, true, "Native")] // ntfs-3g, exfat-fuse on a local block device (D-30)
        [InlineData("fuseblk", 0x65735546u, false, "Virtual")] // not the file's own block device
        [InlineData("fuse.sshfs", 0x65735546u, false, "Virtual")]
        [InlineData("fuse.bindfs", 0x65735546u, false, "Virtual")]
        [InlineData("virtiofs", 0x6a656a63u, false, "Virtual")]
        [InlineData("9p", 0x01021997u, false, "Virtual")]
        [InlineData("drvfs", 0x53464846u, false, "Virtual")]
        [InlineData("nfs4", 0x6969u, false, "Network")]
        [InlineData("cifs", 0xff534d42u, false, "Network")]
        [InlineData("ocfs2", 0x7461636fu, true, "Network")]
        [InlineData("mysteryfs", 0x1234u, false, "Unknown")]
        [InlineData("mysteryfs", 0x1234u, true, "Native")]
        public void Linux_mounts(string format, uint type, bool blockBacked, string expected)
        {
            var volume = DatabaseVolumePolicy.ClassifyLinuxMount(format, type, blockBacked);
            volume.Class.ToString().Should().Be(expected);
            volume.FileSystem.Should().Be(format);
        }

        [Theory]
        [InlineData("NTFS", 3u, "Native")]
        [InlineData("ReFS", 3u, "Native")]
        [InlineData("exFAT", 2u, "Native")]
        [InlineData("FAT32", 2u, "Native")]
        [InlineData("FAT", 2u, "Native")]
        [InlineData("NTFS", 6u, "Native")]
        [InlineData("NTFS", 4u, "Network")]
        [InlineData("NTFS", 0u, "Unknown")]
        [InlineData("NTFS", 1u, "Unknown")]
        [InlineData("CDFS", 5u, "Unknown")]
        // A local drive letter is not enough: WinFsp/Dokan drives (rclone, cloud drives) report DRIVE_FIXED,
        // and Cluster Shared Volumes sit under C:\ClusterStorage, written by several nodes.
        [InlineData("FUSE-rclone", 3u, "Virtual")]
        [InlineData("Dokan", 3u, "Unknown")]
        [InlineData("CSVFS", 3u, "Network")]
        [InlineData("MysteryFS", 3u, "Unknown")]
        public void Windows_drives(string format, uint driveType, string expected)
        {
            DatabaseVolumePolicy.ClassifyWindows(format, driveType).Class.ToString().Should().Be(expected);
        }

        [Theory]
        [InlineData("apfs", true, "Native")]
        [InlineData("hfs", true, "Native")]
        [InlineData("exfat", true, "Native")]
        [InlineData("msdos", true, "Native")]
        [InlineData("smbfs", false, "Network")]
        [InlineData("nfs", false, "Network")]
        [InlineData("afpfs", false, "Network")]
        [InlineData("webdav", false, "Network")]
        [InlineData("macfuse", true, "Virtual")]
        public void Darwin_volumes(string type, bool local, string expected)
        {
            DatabaseVolumePolicy.ClassifyDarwin(type, local).Class.ToString().Should().Be(expected);
        }

        [Theory]
        [InlineData("vfat", true)]
        [InlineData("exfat", true)]
        [InlineData("exFAT", true)]
        [InlineData("FAT32", true)]
        [InlineData("msdos", true)]
        [InlineData("NTFS", false)]
        [InlineData("ext4", false)]
        public void Fat_file_ids_are_unstable(string fileSystem, bool unstable)
        {
            new StorageVolume(StorageClass.Native, fileSystem).UnstableIdentity.Should().Be(unstable);
        }

        [Fact]
        public void The_test_directory_is_native()
        {
            var directory = Path.Combine(Path.GetTempPath(), "litedb-classify-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var filename = Path.Combine(DatabaseFileIdentity.CanonicalPath(directory), "probe.db");
                File.WriteAllBytes(filename, new byte[] { 1 });
                using var handle = DatabaseFileIdentity.Open(filename, true, false);
                DatabaseVolumePolicy.Classify(handle, filename).Class.Should().Be(StorageClass.Native);
                DatabaseVolumePolicy.QualifyDirectory(filename).Class.Should().Be(StorageClass.Native);
            }
            finally { Directory.Delete(directory, true); }
        }

        [Theory]
        [InlineData("Network", "nfs4", "network storage (nfs4)")]
        [InlineData("Virtual", "fuse.sshfs", "virtual storage (fuse.sshfs)")]
        [InlineData("Unknown", "0x1234", "storage of unknown locality (0x1234)")]
        public void The_refusal_names_the_class_the_file_system_the_reason_and_the_opt_in(string storageClass, string fileSystem, string where)
        {
            var refusal = new UnqualifiedStorageException("/data/app.db", new StorageVolume((StorageClass)Enum.Parse(typeof(StorageClass), storageClass), fileSystem));
            refusal.Message.Should().Contain("'/data/app.db'").And.Contain(where).And.Contain("Admission=unsafe-shared-storage")
                .And.Contain("EngineSettings.Admission").And.Contain("docs/storage-support.md").And.Contain("corrupt");
        }

        // Rows as the kernel wrote them (6.8), and the device that stat reported for the path. A systemd automount keeps
        // its autofs mount below the drive it mounts there.
        [Theory]
        [InlineData("/proc/sys/fs/binfmt_misc/status", "0:36",
            "26 1 252:0 / / rw,relatime shared:1 - ext4 /dev/mapper/ubuntu--vg-ubuntu--lv rw",
            "25 26 0:24 / /proc rw,relatime shared:13 - proc proc rw",
            "38 25 0:33 / /proc/sys/fs/binfmt_misc rw,relatime shared:14 - autofs systemd-1 rw,fd=32,pgrp=1,timeout=0",
            "50 38 0:36 / /proc/sys/fs/binfmt_misc rw,nosuid shared:48 - binfmt_misc binfmt_misc rw")]
        // The same two mounts listed the other way round: the parent decides, not the order.
        [InlineData("/proc/sys/fs/binfmt_misc/status", "0:36",
            "50 38 0:36 / /proc/sys/fs/binfmt_misc rw,nosuid shared:48 - binfmt_misc binfmt_misc rw",
            "38 26 0:33 / /proc/sys/fs/binfmt_misc rw,relatime shared:14 - autofs systemd-1 rw,fd=32,pgrp=1,timeout=0",
            "26 1 252:0 / / rw,relatime shared:1 - ext4 /dev/mapper/ubuntu--vg-ubuntu--lv rw")]
        // A tmpfs on /mnt covers an older one there, and with it the longer mount point /mnt/b.
        [InlineData("/mnt/b/x.db", "0:82",
            "899 1 252:0 / / ro,relatime master:1 - ext4 /dev/mapper/ubuntu--vg-ubuntu--lv rw",
            "1244 899 0:80 / /mnt rw,nosuid,nodev,relatime - tmpfs tmpfs rw,mode=755",
            "1245 1244 0:81 / /mnt/b rw,nosuid,nodev,relatime - tmpfs tmpfs rw,mode=755",
            "1246 1244 0:82 / /mnt rw,nosuid,nodev,relatime - tmpfs tmpfs rw,mode=755")]
        [InlineData("/mnt/my drive/x.db", "8:17",
            "899 1 252:0 / / ro,relatime master:1 - ext4 /dev/mapper/ubuntu--vg-ubuntu--lv rw",
            "900 899 8:17 / /mnt/my\\040drive rw,relatime - fuseblk /dev/sdb1 rw",
            "901 899 8:18 / /mnt/my rw,relatime - ext4 /dev/sdb2 rw")]
        public void The_visible_mount_of_a_path_is_found(string filename, string device, params string[] mountinfo)
        {
            DatabaseVolumePolicy.Mount(filename, mountinfo)[2].Should().Be(device);
        }

        // Real stacked mounts, where this machine has them (systemd's automount of binfmt_misc): the mount found for the
        // path is the device the path is on.
        [Fact]
        public void The_mount_found_for_a_stacked_mount_point_is_the_visible_one()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || !DatabaseFileIdentity.PlatformSupported) return;
            var stacked = File.ReadAllLines("/proc/self/mountinfo").Select(line => line.Split(' ')[4])
                .GroupBy(point => point).Where(point => point.Count() > 1 && Directory.Exists(point.Key)).Select(point => point.Key);
            foreach (var point in stacked)
            {
                var stat = new byte[256];
                using (var directory = DatabaseFileIdentity.OpenDirectory(point)) DatabaseUnixNative.Stat(directory, stat).Should().Be(0);
                var device = DatabaseUnixNative.StatDevice(stat); // below major 4096 and minor 256: no split fields
                DatabaseVolumePolicy.Mount(point)[2].Should().Be((device >> 8) + ":" + (device & 0xff), point);
            }
        }

        [Fact]
        public void Linux_mount_table_classifies_dev_shm_as_native()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || !Directory.Exists("/dev/shm")) return;
            var filename = Path.Combine("/dev/shm", "litedb-classify-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(filename, new byte[] { 1 });
            try
            {
                using var handle = DatabaseFileIdentity.Open(filename, true, false);
                var volume = DatabaseVolumePolicy.Classify(handle, filename);
                volume.Class.Should().Be(StorageClass.Native);
                volume.FileSystem.Should().Be("tmpfs");
            }
            finally { File.Delete(filename); }
        }
    }
}
