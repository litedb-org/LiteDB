#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// How long an open waits for other processes: the operation timeout of the database (its TIMEOUT
    /// pragma), as an operation waits for the writer. An opener does not know the pragma yet, so it is
    /// read from the header page, and only once a wait really lasts: an open that finds the way free
    /// reads nothing extra. Without a readable header the default of 60 seconds counts.
    /// </summary>
    internal sealed class SharedOpenWait
    {
        internal static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(60);
        // No open gives up before this, so nothing is read for a shorter wait. The smallest pragma is 1 s.
        internal static readonly TimeSpan Short = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan Look = TimeSpan.FromSeconds(1);
        private const int MaximumSeconds = 20 * 24 * 60 * 60; // what WaitOne accepts, as everywhere
        private readonly EngineSettings _settings;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private TimeSpan _worked, _looked;
        private string _files;
        private TimeSpan? _limit;
#if DEBUG || TESTING
        /// <summary>Test hook: the limit instead of the pragma.</summary>
        [ThreadStatic] internal static TimeSpan? TestLimit;
        /// <summary>Observer: this wait is about to look at the files of the database.</summary>
        [ThreadStatic] internal static Action Looking;
#endif

        internal SharedOpenWait(EngineSettings settings) => _settings = settings;

        internal TimeSpan Limit => _limit ??= ReadLimit();

        /// <summary>
        /// Whether a wait for the process that opens, closes or rebuilds the database is over. That
        /// process can be converting a large file of an earlier version or recovering a large log, which
        /// takes as long as it takes. So the limit counts from the last visible change of the files it
        /// works on: work that goes on is waited for, a process that hangs or is suspended is not.
        /// </summary>
        internal bool Expired()
        {
            var now = _clock.Elapsed;
#if DEBUG || TESTING
            if (now < Short && TestLimit == null) return false;
#else
            if (now < Short) return false;
#endif
            var limit = this.Limit;
            if (_files == null || now - _looked >= Look || now - _worked >= limit)
            {
#if DEBUG || TESTING
                Looking?.Invoke();
#endif
                var files = this.Files();
                if (_files != null && files != _files) _worked = now;
                _files = files;
                _looked = now;
            }
            return now - _worked >= limit;
        }

        /// <param name="reason">What was waited for, and what the user can do.</param>
        internal LiteException Refused(string reason) =>
            new LiteException(LiteException.LOCK_TIMEOUT, "Database '" + _settings.Filename + "' could not be opened in Shared mode within " +
                this.Limit + " (the TIMEOUT pragma of the database): " + reason);

        private TimeSpan ReadLimit()
        {
#if DEBUG || TESTING
            if (TestLimit.HasValue) return TestLimit.Value;
#endif
            try
            {
                using var file = new FileStream(_settings.Filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var data = _settings.Password == null ? file : (Stream)new AesStream(_settings.Password, file, allowRecovery: false);
                var header = new byte[Constants.PAGE_SIZE];
                data.Position = 0;
                data.ReadRequired(header, 0, header.Length);
                var seconds = BitConverter.ToInt32(header, EnginePragmas.P_TIMEOUT);
                if (seconds > 0 && Encoding.UTF8.GetString(header, HeaderPage.P_HEADER_INFO, HeaderPage.HEADER_INFO.Length) == HeaderPage.HEADER_INFO)
                    return TimeSpan.FromSeconds(Math.Min(seconds, MaximumSeconds));
            }
            // A file that is being created or converted, a wrong password, denied access: the open itself reports it.
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is LiteException ||
                error is System.Security.Cryptography.CryptographicException) { }
            return DefaultLimit;
        }

        // Length and write time of what a conversion (also while it sorts, see LiteEngine.ShowProgress), a
        // recovery, a checkpoint or a rebuild writes. Through
        // a handle: Windows updates the directory entry of an open file late.
        private string Files()
        {
            var text = new StringBuilder();
            foreach (var path in new[]
            {
                _settings.Filename, FileHelper.GetLogFile(_settings.Filename),
                FileHelper.GetSuffixFile(_settings.Filename, "-temp", false)
            })
            {
                try
                {
                    using var file = DatabaseFileIdentity.Open(path, readOnly: true, create: false);
                    text.Append(RandomAccess.GetLength(file)).Append('/').Append(File.GetLastWriteTimeUtc(file).Ticks);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { }
                text.Append('|');
            }
            return text.ToString();
        }
    }
}
#endif
