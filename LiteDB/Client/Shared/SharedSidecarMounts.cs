using System.IO;
using System.Runtime.InteropServices;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// The data file, its WAL (<c>-log</c>), the one-file coordination file (<c>-shm</c>) and the
    /// main-mutex lock file (<c>-lock</c>) must be the same files for every Shared participant.
    /// Admission already refuses a file-only bind mount of the data file. A file bind of a sidecar
    /// (for example a container that maps its own <c>-log</c> over the shared directory) would give
    /// one authority two WALs, or two unfenced writers, so commits could be silently lost.
    /// <para>
    /// Linux only: a mount namespace exists only there. A namespace that mounts its own sidecar
    /// always sees that file (a bind target must exist), so each participant checking its own view
    /// at authority open, and again whenever it opens or creates the WAL, refuses the split side.
    /// macOS has no per-process mount namespaces. Windows server-container silos are not covered
    /// by this check; a split <c>-shm</c> there is still refused by <see cref="DatabaseCoordinationLock"/>.
    /// </para>
    /// </summary>
    internal static class SharedSidecarMounts
    {
        private static bool Linux => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

        /// <summary>Authority open: every sidecar, using statx with the mountinfo fallback.</summary>
        internal static void Require(string filename, string coordination)
        {
            if (!Linux) return;
            foreach (var path in new[] { coordination, FileHelper.GetLogFile(filename), SharedLockFile.PathFor(filename) })
                if (DatabaseVolumePolicy.IsFileOnlyMount(path)) throw Split(path);
        }

        /// <summary>
        /// A Shared WAL open or create. Only the statx answer: the full mountinfo scan stays at
        /// authority open, which already covered kernels without the statx mount ID.
        /// </summary>
        internal static void RequireLog(string log)
        {
            if (Linux && DatabaseMountIdentity.IsFileMount(log) == true) throw Split(log);
        }

        internal static IOException Split(string path) => new IOException(
            "Shared sidecar split refused: '" + path + "' is a separate file mount. Every process must reach the " +
            "database's WAL (-log), coordination file (-shm) and lock file (-lock) in the database directory itself, " +
            "not through a per-container or per-namespace file bind mount; otherwise commits can be lost.");
    }
}
