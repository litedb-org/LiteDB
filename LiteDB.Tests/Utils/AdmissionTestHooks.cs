using System;
using System.Collections.Concurrent;
using System.Linq;
using LiteDB.Client.Shared;

namespace LiteDB.Tests
{
    /// <summary>
    /// Forces the storage class of paths, an unsupported platform, or ignored locks for native admission
    /// (DatabaseFileIdentity.ForcedVolume / UnsupportedPlatform / IgnoredLocks / NoFinalPath). The hooks are process-wide
    /// statics: tests in parallel classes register their own paths here instead of replacing
    /// another test's delegate. LITEDB_TEST_STORAGE_CLASS still forces every other path.
    /// </summary>
    internal static class AdmissionTestHooks
    {
        private static readonly ConcurrentDictionary<string, int> Volumes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, StorageVolume> Classes = new ConcurrentDictionary<string, StorageVolume>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, int> Platforms = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, int> Ignored = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, int> Directories = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, int> Pathless = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, StorageVolume> DirectoryClasses = new ConcurrentDictionary<string, StorageVolume>(StringComparer.Ordinal);

        static AdmissionTestHooks()
        {
            var environment = DatabaseFileIdentity.ForcedVolume;
            DatabaseFileIdentity.ForcedVolume = path => Paused.TryRemove(path, out var pause) && Pause(pause) ? null
                : Volumes.ContainsKey(path) && Classes.TryGetValue(path, out var volume)
                ? volume : Under(path) ?? environment?.Invoke(path);
            DatabaseFileIdentity.UnsupportedPlatform = path => Platforms.ContainsKey(path) ||
                Platforms.Keys.Any(database => SameDirectory(database, path));
            DatabaseFileIdentity.IgnoredLocks = path => Ignored.ContainsKey(path);
            DatabaseFileIdentity.NoFinalPath = path => Pathless.Keys.Any(directory => path.StartsWith(directory, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Volume classification is asked with the canonical path (or the database path of a missing file).
        /// The default is network storage, the most common unqualified storage.</summary>
        internal static IDisposable UnsupportedVolume(string canonicalPath, StorageClass storageClass = StorageClass.Network, string fileSystem = "nfs4") =>
            Volume(canonicalPath, storageClass, fileSystem);

        private static readonly ConcurrentDictionary<string, Action> Paused = new ConcurrentDictionary<string, Action>(StringComparer.Ordinal);

        /// <summary>Runs <paramref name="pause"/> once, when the opened file's storage is classified: a share whose server
        /// does not answer hangs there. The path keeps its real class.</summary>
        internal static void PauseNextClassification(string canonicalPath, Action pause) => Paused[canonicalPath] = pause;

        private static bool Pause(Action pause) { pause(); return true; }

        /// <summary>Forces any class, also <see cref="StorageClass.Native"/> for storage that is not.</summary>
        internal static IDisposable Volume(string canonicalPath, StorageClass storageClass, string fileSystem)
        {
            Classes[canonicalPath] = new StorageVolume(storageClass, fileSystem);
            return Register(Volumes, canonicalPath);
        }

        /// <summary>Forces the class of every path in <paramref name="directory"/> (the database, its rebuild
        /// candidate and its WAL), for example a FAT volume whose file IDs a rename changes.</summary>
        internal static IDisposable VolumeUnder(string directory, StorageClass storageClass, string fileSystem)
        {
            var prefix = directory.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
            DirectoryClasses[prefix] = new StorageVolume(storageClass, fileSystem);
            return Register(Directories, prefix);
        }

        private static StorageVolume Under(string path)
        {
            foreach (var prefix in Directories.Keys)
                if (path.StartsWith(prefix, StringComparison.Ordinal) && DirectoryClasses.TryGetValue(prefix, out var volume)) return volume;
            return null;
        }

        /// <summary>The trial lock of the enforcement probe succeeds, as on a lock-forwarding FUSE mount.</summary>
        internal static IDisposable IgnoredLocks(string canonicalPath) => Register(Ignored, canonicalPath);

        /// <summary>Windows reports no path name for files in <paramref name="directory"/>, as on an ImDisk volume.</summary>
        internal static IDisposable NoFinalPath(string directory) => Register(Pathless, directory);

        /// <summary>Platform qualification is asked with the full path. A real platform without the ABI has it for
        /// every file, so the hook covers every file in the database's directory too: its rebuild candidate,
        /// WAL and path fence take the route they take there.</summary>
        internal static IDisposable UnsupportedPlatform(string fullPath) => Register(Platforms, fullPath);

        private static bool SameDirectory(string database, string path) =>
            string.Equals(System.IO.Path.GetDirectoryName(database), System.IO.Path.GetDirectoryName(path), StringComparison.Ordinal);

        private static IDisposable Register(ConcurrentDictionary<string, int> paths, string path)
        {
            paths.AddOrUpdate(path, 1, (_, count) => count + 1);
            return new Registration(paths, path);
        }

        private sealed class Registration : IDisposable
        {
            private readonly ConcurrentDictionary<string, int> _paths;
            private string _path;
            internal Registration(ConcurrentDictionary<string, int> paths, string path) { _paths = paths; _path = path; }
            public void Dispose()
            {
                var path = System.Threading.Interlocked.Exchange(ref _path, null);
                if (path == null) return;
                if (_paths.AddOrUpdate(path, 0, (_, count) => count - 1) <= 0) _paths.TryRemove(path, out _);
            }
        }
    }
}
