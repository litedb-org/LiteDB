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
        /// An open on a platform without the native lock ABI (<see cref="PlatformFailure"/>). The volume cannot be
        /// classified natively; on Linux the mount table still names the file system, and network or virtual
        /// storage found there is refused as on other platforms unless the settings opt in. Everything else opens
        /// without native admission and reports it once (D-23).
        /// </summary>
        internal static void RequirePlatformStorage(EngineSettings settings)
        {
            var volume = MountTableVolume(settings.Filename);
            if (volume != null && volume.Class != StorageClass.Native)
            {
                var storage = new UnqualifiedStorageException(settings.Filename, volume);
                if (settings.Admission != AdmissionMode.UnsafeSharedStorage)
                    throw new IOException("Database admission refused: " + storage.Message, storage);
                AdmissionDiagnostics.UnsafeStorage(settings.Filename, volume.ClassName, volume.FileSystem, storage.Reason);
                return;
            }
            AdmissionDiagnostics.UnsafeStorage(settings.Filename, "local", volume?.FileSystem ?? "unknown", "platform");
        }

        // Linux only, managed code only: the longest mount point of the full path (symlinks unresolved).
        private static StorageVolume MountTableVolume(string filename)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return null;
            try
            {
                var mount = DatabaseVolumePolicy.Mount(System.IO.Path.GetFullPath(filename));
                var separator = Array.IndexOf(mount, "-");
                if (separator < 0 || separator + 1 >= mount.Length) return null;
                // Without statfs an unlisted format is not refused: only known remote or virtual formats are.
                return DatabaseVolumePolicy.ClassifyLinuxMount(mount[separator + 1], 0, blockBacked: true);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return null; }
        }

        // The remedy for a refused explicit one-file open: the legacy protocol needs no native admission.
        internal const string OneFileRemedy = "Remove Shared One File=true from the connection string to open with legacy Shared coordination.";

        internal const string OneFileUnqualified = "One-file Shared (Shared One File=true) needs native admission on a local file system, " +
            "even with " + UnqualifiedStorageException.OptIn + ". " + OneFileRemedy;

        // A legacy Shared file on an unsupported platform opens without native admission (D-23).
        internal static void NormalizeShared(EngineSettings settings)
        {
            if (!IsFile(settings)) return;
            settings.NativeAdmissionOff = PlatformFailure(settings.Filename);
            if (settings.NativeAdmissionOff == null) Normalize(settings);
            else RequirePlatformStorage(settings);
        }

        // Storage that cannot hold native admission is refused, unless the settings opt in: legacy Shared then
        // opens without native admission (D-23). Shared one-file requires native admission: an explicit request
        // refuses there, before creating a file, and the default selection falls back to legacy.
        internal static NativeAdmission OpenShared(EngineSettings settings, bool readOnlyFallback = false)
        {
            if (!IsFile(settings)) return null;
            var explicitOneFile = settings.SharedOneFile && settings.SharedOneFileOverride == true;
            if (settings.NativeAdmissionOff == null)
            {
                var admission = Open(settings, shared: true, readOnlyFallback: readOnlyFallback, allowUnqualified: !explicitOneFile);
                if (admission != null)
                {
                    settings.NativeAdmitted = true;
                    return admission;
                }
            }
            if (explicitOneFile)
                throw new System.PlatformNotSupportedException("SharedOneFile requires native database admission: " + settings.NativeAdmissionOff + ". " + OneFileRemedy);
            if (settings.SharedOneFile) settings.SharedOneFile = false;
            return null;
        }
    }
}
