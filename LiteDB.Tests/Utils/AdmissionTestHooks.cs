using System;
using System.Collections.Concurrent;
using LiteDB.Client.Shared;

namespace LiteDB.Tests
{
    /// <summary>
    /// Forces the storage class of paths, an unsupported platform, or ignored locks for native admission
    /// (DatabaseFileIdentity.ForcedVolume / UnsupportedPlatform / IgnoredLocks). The hooks are process-wide
    /// statics: tests in parallel classes register their own paths here instead of replacing
    /// another test's delegate. LITEDB_TEST_STORAGE_CLASS still forces every other path.
    /// </summary>
    internal static class AdmissionTestHooks
    {
        private static readonly ConcurrentDictionary<string, int> Volumes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, StorageVolume> Classes = new ConcurrentDictionary<string, StorageVolume>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, int> Platforms = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, int> Ignored = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        static AdmissionTestHooks()
        {
            var environment = DatabaseFileIdentity.ForcedVolume;
            DatabaseFileIdentity.ForcedVolume = path => Volumes.ContainsKey(path) && Classes.TryGetValue(path, out var volume)
                ? volume : environment?.Invoke(path);
            DatabaseFileIdentity.UnsupportedPlatform = path => Platforms.ContainsKey(path);
            DatabaseFileIdentity.IgnoredLocks = path => Ignored.ContainsKey(path);
        }

        /// <summary>Volume classification is asked with the canonical path (or the database path of a missing file).
        /// The default is network storage, the most common unqualified storage.</summary>
        internal static IDisposable UnsupportedVolume(string canonicalPath, StorageClass storageClass = StorageClass.Network, string fileSystem = "nfs4") =>
            Volume(canonicalPath, storageClass, fileSystem);

        /// <summary>Forces any class, also <see cref="StorageClass.Native"/> for storage that is not.</summary>
        internal static IDisposable Volume(string canonicalPath, StorageClass storageClass, string fileSystem)
        {
            Classes[canonicalPath] = new StorageVolume(storageClass, fileSystem);
            return Register(Volumes, canonicalPath);
        }

        /// <summary>The trial lock of the enforcement probe succeeds, as on a lock-forwarding FUSE mount.</summary>
        internal static IDisposable IgnoredLocks(string canonicalPath) => Register(Ignored, canonicalPath);

        /// <summary>Platform qualification is asked with the full path.</summary>
        internal static IDisposable UnsupportedPlatform(string fullPath) => Register(Platforms, fullPath);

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
