using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    internal static class SharedCoordinationPolicy
    {
        internal const string DisableMappedSwitch = "LiteDB.DisableSharedMappedReads";
        internal const string DisableMappedEnvironment = "LITEDB_DISABLE_SHARED_MAPPED_READS";

        // Configure before creating connections; existing authorities retain their contract.
        internal static bool MappedReadsDisabled => Enabled(DisableMappedSwitch, DisableMappedEnvironment);

        internal static void RequireFileLocking()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                ((AppContext.TryGetSwitch("System.IO.DisableFileLocking", out var disabled) && disabled) ||
                 EnvironmentEnabled("DOTNET_SYSTEM_IO_DISABLEFILELOCKING")))
            {
                Reachability.Sometimes("refusal:shared-file-locking-disabled");
                throw new PlatformNotSupportedException("Shared readers require OS file-sharing locks. " +
                    "Remove System.IO.DisableFileLocking / DOTNET_SYSTEM_IO_DISABLEFILELOCKING before process startup.");
            }
        }

#if NET8_0_OR_GREATER
        private static readonly string[] QualifiedFormats = { "ext2", "ext3", "ext4", "xfs", "btrfs", "NTFS", "ReFS", "apfs" };

        // Shared by runtime qualification and the mapped-test directory fixture.
        // Never enumerate mounts here: DriveInfo.GetDrives() reaches getmntinfo(3)
        // on .NET 8/9 macOS, whose process-static buffer makes concurrent opens
        // fail with an uncatchable AccessViolationException (dotnet/runtime#122637).
        internal static string VolumeFailure(string filename)
        {
            DriveInfo drive = null;
            var type = DriveType.Unknown;
            string format = null;
            try
            {
                drive = Volume(Path.GetFullPath(filename), out type);
                if (type == DriveType.Fixed) format = drive.DriveFormat;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is ArgumentException || error is NotSupportedException)
            {
                return "volume: " + filename + ": " + error.Message;
            }
            return type == DriveType.Fixed && QualifiedFormats.Contains(format)
                ? null : "volume: " + drive?.Name + "/" + type + "/" + format;
        }

        // Classifies the filesystem that holds the path itself, not the longest
        // mount-name prefix, so a symlinked directory cannot borrow its parent's
        // volume. Unix: statfs(path) per property; Windows: the drive-letter root,
        // the same scope the former drive enumeration matched (UNC stays unqualified).
        private static DriveInfo Volume(string path, out DriveType type)
        {
            type = DriveType.Unknown;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var root = Path.GetPathRoot(path);
                if (root == null || root.Length != 3 || root[1] != ':' || !char.IsLetter(root[0]) ||
                    (root[2] != '\\' && root[2] != '/')) return null;
                var letter = new DriveInfo(root);
                type = letter.DriveType;
                return letter;
            }
            // A database that does not exist yet is created on its nearest existing ancestor's volume.
            for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                var drive = new DriveInfo(current);
                type = drive.DriveType;
                if (type != DriveType.NoRootDirectory) return drive;
            }
            type = DriveType.Unknown;
            return null;
        }
#endif

        // Our opt-out gives an explicit switch precedence. Runtime file-locking
        // precedence differs across .NET versions, so reject either disabling knob.
        private static bool Enabled(string name, string environment)
        {
            if (AppContext.TryGetSwitch(name, out var value)) return value;
            return EnvironmentEnabled(environment);
        }

        private static bool EnvironmentEnabled(string environment)
        {
            var text = Environment.GetEnvironmentVariable(environment);
            return text == "1" || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase);
        }
    }
}
