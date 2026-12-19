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

        // A legacy Shared file on an unsupported platform opens without native admission (D-23).
        internal static void NormalizeShared(EngineSettings settings)
        {
            if (!IsFile(settings)) return;
            settings.NativeAdmissionOff = PlatformFailure(settings.Filename);
            if (settings.NativeAdmissionOff == null) Normalize(settings);
        }

        // Unqualified storage keeps the legacy Shared protocol without native admission (D-23).
        internal static NativeAdmission OpenShared(EngineSettings settings)
        {
            if (!IsFile(settings) || settings.NativeAdmissionOff != null) return null;
            var admission = Open(settings, shared: true, allowUnqualified: true);
            if (admission == null) settings.NativeAdmissionOff = UnqualifiedStorage;
            else settings.NativeAdmitted = true;
            return admission;
        }
    }
}
