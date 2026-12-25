using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using IOPath = System.IO.Path;

namespace LiteDB.Tests
{
    /// <summary>
    /// Resolves binary test fixtures stored in litedb-org/LiteDB-Artifacts and pinned by
    /// Resources/artifacts.json. Order: $LITEDB_ARTIFACTS_DIR, per-user cache, download.
    /// Every returned file has been verified against the manifest SHA-256.
    /// </summary>
    public static class ArtifactFixtures
    {
        public const string DirectoryVariable = "LITEDB_ARTIFACTS_DIR";
        public const string ManifestResource = "LiteDB.Tests.Resources.artifacts.json";
        public const string RawBaseUrl = "https://raw.githubusercontent.com/litedb-org/LiteDB-Artifacts/";

        private static readonly Lazy<ArtifactManifest> _manifest = new Lazy<ArtifactManifest>(LoadEmbeddedManifest);
        private static readonly ArtifactDownloader _downloader = new ArtifactDownloader();

        /// <summary>
        /// Return a local, hash-verified path for the named artifact.
        /// </summary>
        public static string Path(string name)
        {
            return Resolve(
                _manifest.Value,
                name,
                Environment.GetEnvironmentVariable(DirectoryVariable),
                IOPath.Combine(IOPath.GetTempPath(), "litedb-artifacts"),
                _downloader.Download);
        }

        internal static string Resolve(
            ArtifactManifest manifest,
            string name,
            string overrideDirectory,
            string cacheRoot,
            Action<string, string> download)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            if (string.IsNullOrEmpty(name)) throw new ArgumentNullException(nameof(name));

            if (!manifest.Files.TryGetValue(name, out var entry))
            {
                throw new KeyNotFoundException(
                    $"Artifact '{name}' is not listed in manifest {manifest.Source}. " +
                    "Upload it to LiteDB-Artifacts and add it to LiteDB.Tests/Resources/artifacts.json.");
            }

            var relative = entry.Path.Replace('/', IOPath.DirectorySeparatorChar);

            if (!string.IsNullOrEmpty(overrideDirectory))
            {
                var local = IOPath.Combine(overrideDirectory, relative);

                if (!File.Exists(local))
                {
                    throw new FileNotFoundException(
                        $"Artifact '{name}' not found at '{local}' ({DirectoryVariable}={overrideDirectory}).", local);
                }

                Verify(name, entry, local, $"{DirectoryVariable} file '{local}'");

                return local;
            }

            var cached = IOPath.Combine(cacheRoot, manifest.Revision, relative);

            if (File.Exists(cached))
            {
                Verify(name, entry, cached, $"cache file '{cached}'");

                return cached;
            }

            var url = RawBaseUrl + manifest.Revision + "/" + entry.Path;
            var directory = IOPath.GetDirectoryName(cached);
            Directory.CreateDirectory(directory);

            var temp = IOPath.Combine(directory, IOPath.GetFileName(cached) + "." + Guid.NewGuid().ToString("n") + ".tmp");

            try
            {
                download(url, temp);
                Verify(name, entry, temp, $"download '{url}'");
                Publish(temp, cached);
            }
            finally
            {
                TryDelete(temp);
            }

            // A racing writer may have published first; its file must match as well.
            Verify(name, entry, cached, $"cache file '{cached}'");

            return cached;
        }

        internal static ArtifactManifest ParseManifest(string json, string source)
        {
            var doc = JsonSerializer.Deserialize(json).AsDocument;
            var revision = doc["revision"].AsString;

            if (revision == null || revision.Length != 40)
            {
                throw new InvalidDataException($"Manifest {source} must pin a 40-hex LiteDB-Artifacts revision.");
            }

            var files = new Dictionary<string, ArtifactEntry>(StringComparer.Ordinal);

            foreach (var file in doc["files"].AsDocument)
            {
                var item = file.Value.AsDocument;
                var path = item["path"].AsString;
                var sha256 = item["sha256"].AsString;

                if (string.IsNullOrEmpty(path) || sha256 == null || sha256.Length != 64)
                {
                    throw new InvalidDataException($"Manifest {source} entry '{file.Key}' needs a path and a 64-hex sha256.");
                }

                files[file.Key] = new ArtifactEntry(path, sha256.ToLowerInvariant());
            }

            return new ArtifactManifest(source, revision, files);
        }

        internal static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                var hash = sha.ComputeHash(stream);

                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static void Verify(string name, ArtifactEntry entry, string file, string source)
        {
            var actual = ComputeSha256(file);

            if (actual != entry.Sha256)
            {
                throw new InvalidDataException(
                    $"Artifact '{name}' hash mismatch from {source}: expected sha256 {entry.Sha256}, actual {actual}.");
            }
        }

        private static void Publish(string temp, string target)
        {
            try
            {
                File.Move(temp, target);
            }
            catch (IOException) when (File.Exists(target))
            {
                // Another caller published first; the caller re-verifies the winner.
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static ArtifactManifest LoadEmbeddedManifest()
        {
            using (var stream = typeof(ArtifactFixtures).Assembly.GetManifestResourceStream(ManifestResource))
            {
                if (stream == null)
                {
                    throw new InvalidOperationException($"Embedded manifest {ManifestResource} is missing.");
                }

                using (var reader = new StreamReader(stream))
                {
                    return ParseManifest(reader.ReadToEnd(), "LiteDB.Tests/Resources/artifacts.json");
                }
            }
        }
    }

    /// <summary>
    /// Downloads one file, asking again after HTTP 429, HTTP 5xx, a timeout or a broken connection.
    /// Any other answer fails at once, and the caller verifies the content.
    /// scripts/download_retry.py and scripts/download-retry.ps1 follow the same rules.
    /// </summary>
    internal sealed class ArtifactDownloader
    {
        internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Time all downloads of this process may spend on waiting and asking again, so that a host that
        /// refuses many requests cannot use up the 300 s test session. A first attempt is always made and
        /// not counted: if the host never answers, each test waits for its own first attempt.
        /// </summary>
        internal static readonly TimeSpan RetryBudget = TimeSpan.FromSeconds(60);

        private static readonly TimeSpan _attemptTimeout = TimeSpan.FromSeconds(60);

        // Four attempts in all.
        private static readonly int[] _pauseSeconds = { 3, 9, 27 };

        private readonly TimeSpan _minRetryTimeout;
        private readonly Action<TimeSpan> _sleep;
        private long _budgetTicks = RetryBudget.Ticks;

        public ArtifactDownloader(Action<TimeSpan> sleep = null, int minRetrySeconds = 10)
        {
            _sleep = sleep ?? Thread.Sleep;
            _minRetryTimeout = TimeSpan.FromSeconds(minRetrySeconds);
        }

        public void Download(string url, string target)
        {
#if NETFRAMEWORK
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
#endif
            var attempts = new List<string>();
            var timeout = _attemptTimeout;

            using (var client = new HttpClient())
            {
                while (true)
                {
                    var watch = Stopwatch.StartNew();
                    var retry = this.TryDownload(client, url, target, timeout, attempts, out var retryAfter);

                    // The first attempt is not a retry; every later one is paid from the budget.
                    if (attempts.Count > 1) Interlocked.Add(ref _budgetTicks, -watch.Elapsed.Ticks);

                    if (retry == null) return;

                    var budget = TimeSpan.FromTicks(Interlocked.Read(ref _budgetTicks));

                    if (retry == false || attempts.Count > _pauseSeconds.Length || budget <= TimeSpan.Zero)
                    {
                        throw new IOException(
                            $"Downloading '{url}' failed. Attempts: {string.Join("; ", attempts)}. " +
                            (retry == true && budget <= TimeSpan.Zero ? $"The {RetryBudget.TotalSeconds} s for retries are used up. " : "") +
                            $"Set {ArtifactFixtures.DirectoryVariable} to a local LiteDB-Artifacts checkout for offline runs.");
                    }

                    var pause = TimeSpan.FromSeconds(_pauseSeconds[attempts.Count - 1]);
                    if (retryAfter > pause) pause = retryAfter < MaxRetryAfter ? retryAfter : MaxRetryAfter;
                    if (pause > budget) pause = budget;

                    Interlocked.Add(ref _budgetTicks, -pause.Ticks);
                    _sleep(pause);

                    // A retry gets the time that is left, but enough to be of use after the last pause.
                    timeout = budget - pause;
                    if (timeout < _minRetryTimeout) timeout = _minRetryTimeout;
                }
            }
        }

        /// <summary>
        /// Return null after a success, otherwise whether another attempt can help.
        /// </summary>
        private bool? TryDownload(HttpClient client, string url, string target, TimeSpan timeout, List<string> attempts, out TimeSpan retryAfter)
        {
            retryAfter = TimeSpan.Zero;

            HttpResponseMessage response;

            try
            {
                // Reads the whole body, so a connection lost halfway fails here as well.
                using (var cancellation = new CancellationTokenSource(timeout))
                {
                    response = client.GetAsync(url, cancellation.Token).GetAwaiter().GetResult();
                }
            }
            catch (HttpRequestException ex)
            {
                attempts.Add(ex.GetBaseException().Message);
                return true;
            }
            catch (OperationCanceledException)
            {
                attempts.Add($"no answer within {timeout.TotalSeconds:0} s");
                return true;
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                attempts.Add("HTTP " + status);

                if (response.IsSuccessStatusCode)
                {
                    using (var input = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        input.CopyTo(output);
                    }

                    return null;
                }

                var header = response.Headers.RetryAfter;
                retryAfter = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.Zero;

                return status == 429 || status >= 500;
            }
        }
    }

    internal sealed class ArtifactManifest
    {
        public ArtifactManifest(string source, string revision, IDictionary<string, ArtifactEntry> files)
        {
            this.Source = source;
            this.Revision = revision;
            this.Files = files;
        }

        public string Source { get; }

        public string Revision { get; }

        public IDictionary<string, ArtifactEntry> Files { get; }
    }

    internal sealed class ArtifactEntry
    {
        public ArtifactEntry(string path, string sha256)
        {
            this.Path = path;
            this.Sha256 = sha256;
        }

        public string Path { get; }

        public string Sha256 { get; }
    }
}
