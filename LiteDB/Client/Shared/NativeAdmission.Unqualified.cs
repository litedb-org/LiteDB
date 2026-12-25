using System.Runtime.InteropServices;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    // D-23: a file database on a platform or volume that native admission does not qualify
    // opens without native admission instead of being refused.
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

        internal const string UnqualifiedStorage = "unqualified storage";

        // The remedy for a refused explicit one-file open: the legacy protocol needs no native admission.
        internal const string OneFileRemedy = "Remove Shared One File=true from the connection string to open with legacy Shared coordination.";

        internal const string OneFileUnqualified = "one-file Shared (Shared One File=true) needs a qualified local filesystem, " +
            "and this storage is not qualified (network storage and volumes of unknown locality are not). " + OneFileRemedy;

        // A legacy Shared file on an unsupported platform opens without native admission (D-23).
        internal static void NormalizeShared(EngineSettings settings)
        {
            if (!IsFile(settings)) return;
            settings.NativeAdmissionOff = PlatformFailure(settings.Filename);
            if (settings.NativeAdmissionOff == null) Normalize(settings);
        }

        // Unqualified storage or platforms keep the legacy Shared protocol without native admission
        // (D-23). Shared one-file requires native admission: an explicit request refuses there,
        // before creating a file, and the default selection falls back to legacy.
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
                settings.NativeAdmissionOff = UnqualifiedStorage;
            }
            if (explicitOneFile)
                throw new System.PlatformNotSupportedException("SharedOneFile requires native database admission: " + settings.NativeAdmissionOff + ". " + OneFileRemedy);
            if (settings.SharedOneFile) settings.SharedOneFile = false;
            return null;
        }
    }
}
