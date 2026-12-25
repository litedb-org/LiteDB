using System;
using System.IO;
using System.Runtime.InteropServices;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    // D-23: storage that cannot hold native admission is refused unless the connection opts in
    // (Admission=unsafe-shared-storage); a platform without the native lock ABI opens without it.
    internal sealed partial class NativeAdmission
    {
        /// <summary>
        /// Why this process cannot take native admission for <paramref name="filename"/> on this
        /// platform, or null. Checked before any native call: callers then open without admission (D-23).
        /// </summary>
        internal static string PlatformFailure(string filename)
        {
            if (!DatabaseFileIdentity.PlatformSupported)
                return "unsupported platform (" + RuntimeInformation.OSDescription + ", " + RuntimeInformation.ProcessArchitecture + ")";
#if DEBUG || TESTING
            if (DatabaseFileIdentity.UnsupportedPlatform?.Invoke(System.IO.Path.GetFullPath(filename)) == true) return "unsupported platform (test)";
#endif
            return null;
        }

        /// <summary>
        /// D-27: a platform without the native lock ABI is not refused by default; local storage opens without
        /// native admission and warns. The one switch for that policy: when true, such a platform is refused like
        /// unqualified storage unless the settings opt in.
        /// </summary>
        internal static readonly bool PlatformRefusedByDefault = false;

        /// <summary>Ends <see cref="EngineSettings.NativeAdmissionOff"/> when the storage could not be classified.</summary>
        internal const string UnclassifiedStorage = "; storage not classified";

        /// <summary>The experimental checkpoint modes need write ordering that only classified local storage proves.</summary>
        internal static bool WithoutOrderingGuarantee(string nativeAdmissionOff) => nativeAdmissionOff != null &&
            (nativeAdmissionOff.StartsWith(UnsafeSharedStorage, StringComparison.Ordinal) || nativeAdmissionOff.EndsWith(UnclassifiedStorage, StringComparison.Ordinal));

        /// <summary>
        /// An open on a platform without the native lock ABI (<paramref name="platform"/>, from <see cref="PlatformFailure"/>).
        /// The volume cannot be classified natively; on Linux the mount table of the real path (symlinks resolved)
        /// still names the file system, and network or virtual storage found there is refused as on other
        /// platforms unless the settings opt in. Everything else opens without native admission and reports it
        /// once. Returns the <see cref="EngineSettings.NativeAdmissionOff"/> reason.
        /// </summary>
        internal static string RequirePlatformStorage(EngineSettings settings, string platform)
        {
            var volume = MountTableVolume(settings.Filename);
            var optIn = settings.Admission == AdmissionMode.UnsafeSharedStorage;
            if (volume != null && volume.Class != StorageClass.Native && volume.Class != StorageClass.Unknown)
            {
                var storage = new UnqualifiedStorageException(settings.Filename, volume);
                if (!optIn) throw new IOException("Database admission refused: " + storage.Message, storage);
                if (!settings.RebuildCandidate) AdmissionDiagnostics.UnsafeStorage(settings.Filename, volume.ClassName, volume.FileSystem, storage.Reason);
                return UnsafeSharedStorage + ": " + volume + ", " + storage.Reason + "; " + platform;
            }
            if (PlatformRefusedByDefault && !optIn)
                throw new IOException("Database admission refused: " + platform + " has no native cross-process locking. Set " +
                    UnqualifiedStorageException.OptIn + " to open the database without it (docs/storage-support.md).");
            var classified = volume != null && volume.Class == StorageClass.Native;
            if (!settings.RebuildCandidate) AdmissionDiagnostics.UnsafeStorage(settings.Filename, classified ? "local" : "unknown", volume?.FileSystem ?? "unknown", "platform");
            return classified ? platform : platform + UnclassifiedStorage;
        }

        // Linux only, managed code only: the longest mount point of the real path. Unknown when not classified.
        private static StorageVolume MountTableVolume(string filename)
        {
            var path = RealPath(filename);
#if DEBUG || TESTING
            var forced = DatabaseFileIdentity.ForcedVolume?.Invoke(path);
            if (forced != null) return forced;
#endif
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return null;
            try
            {
                var mount = DatabaseVolumePolicy.Mount(path);
                var separator = Array.IndexOf(mount, "-");
                if (separator < 0 || separator + 1 >= mount.Length) return null;
                // Without statfs an unlisted format is not refused: only known remote or virtual formats are.
                // It counts as classified local storage, so checkpoint modes 2 and 1 are accepted on it (D-27).
                return DatabaseVolumePolicy.ClassifyLinuxMount(mount[separator + 1], 0, blockBacked: true);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return null; }
        }

        /// <summary>The full path with every symlink resolved in managed code (no native call): a link into a
        /// network mount is classified by that mount. Components that do not exist are kept as they are.</summary>
        internal static string RealPath(string filename, int depth = 0)
        {
            var path = System.IO.Path.GetFullPath(filename);
#if NET6_0_OR_GREATER
            if (depth > 40) throw new IOException("Too many levels of symbolic links: " + filename);
            var root = System.IO.Path.GetPathRoot(path) ?? "/";
            var current = root;
            foreach (var part in path.Substring(root.Length).Split(new[] { System.IO.Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                var next = System.IO.Path.Combine(current, part);
                FileSystemInfo target = null;
                try { target = Directory.Exists(next) ? Directory.ResolveLinkTarget(next, true) : File.ResolveLinkTarget(next, true); }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { }
                current = target == null ? next : RealPath(target.FullName, depth + 1);
            }
            return current;
#else
            return path;
#endif
        }

        // The remedy for a refused explicit one-file open: the legacy protocol needs no native admission.
        internal const string OneFileRemedy = "Remove Shared One File=true from the connection string to open with legacy Shared coordination.";

        internal const string OneFileUnqualified = "One-file Shared (Shared One File=true) needs native admission on a local file system, " +
            "even with " + UnqualifiedStorageException.OptIn + ". " + OneFileRemedy;

        // A legacy Shared file on an unsupported platform opens without native admission (D-23).
        internal static void NormalizeShared(EngineSettings settings)
        {
            if (!IsFile(settings)) return;
            var platform = PlatformFailure(settings.Filename);
            if (platform == null) Normalize(settings);
            else settings.NativeAdmissionOff = RequirePlatformStorage(settings, platform);
        }

        // Storage that cannot hold native admission is refused, unless the settings opt in: legacy Shared then
        // opens with an unlocked entry (D-23). Shared one-file requires native admission: an explicit request
        // refuses there, before creating a file, and the default selection falls back to legacy.
        /// <param name="protectedReads">A reader that takes no part in either protocol (<see cref="SharedProtectedReaders"/>).</param>
        internal static NativeAdmission OpenShared(EngineSettings settings, bool readOnlyFallback = false, bool protectedReads = false)
        {
            if (!IsFile(settings)) return null;
            var explicitOneFile = settings.SharedOneFile && settings.SharedOneFileOverride == true;
            if (settings.NativeAdmissionOff != null && explicitOneFile)
                throw new System.PlatformNotSupportedException("SharedOneFile requires native database admission: " + settings.NativeAdmissionOff + ". " + OneFileRemedy);
            var admission = settings.NativeAdmissionOff != null ? OpenPlatformUnlocked(settings, settings.NativeAdmissionOff, shared: true)
                : Open(settings, shared: true, readOnlyFallback: readOnlyFallback, allowUnqualified: !explicitOneFile, protectedReads: protectedReads);
            settings.NativeAdmitted = !admission.Unlocked;
            if (admission.Unlocked) settings.SharedOneFile = false;
            ReportUnsafeStorage(admission._entry);
            return admission;
        }
    }
}
