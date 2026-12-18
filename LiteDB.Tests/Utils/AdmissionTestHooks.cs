using System;
using System.Collections.Concurrent;
using LiteDB.Client.Shared;

namespace LiteDB.Tests
{
    /// <summary>
    /// Marks paths as unqualified storage or an unsupported platform for native admission
    /// (DatabaseFileIdentity.UnsupportedVolume / UnsupportedPlatform). The hooks are process-wide
    /// statics: tests in parallel classes register their own paths here instead of replacing
    /// another test's delegate.
    /// </summary>
    internal static class AdmissionTestHooks
    {
        private static readonly ConcurrentDictionary<string, int> Volumes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, int> Platforms = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        static AdmissionTestHooks()
        {
            DatabaseFileIdentity.UnsupportedVolume = path => Volumes.ContainsKey(path);
            DatabaseFileIdentity.UnsupportedPlatform = path => Platforms.ContainsKey(path);
        }

        /// <summary>Volume qualification is asked with the canonical path.</summary>
        internal static IDisposable UnsupportedVolume(string canonicalPath) => Register(Volumes, canonicalPath);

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
