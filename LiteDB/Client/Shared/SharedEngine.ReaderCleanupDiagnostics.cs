using System;
using System.Collections.Generic;
using System.Diagnostics;
using LiteDB.Utils;

namespace LiteDB
{
    /// <summary>
    /// Test-only record of what the last-reader cleanup did (<see cref="CheckpointAfterLastReader"/>).
    /// That cleanup is best effort and returns silently, so a test that finds the WAL still
    /// present can report which branch was taken. Production builds compile every call away.
    /// </summary>
    public partial class SharedEngine
    {
#if DEBUG || TESTING
        private const int ReaderCleanupHistory = 16;
        private readonly List<string> _readerCleanup = new List<string>();

        /// <summary>The most recent cleanup outcomes of this connection, oldest first.</summary>
        internal string ReaderCleanupOutcomes
        {
            get { using (UninterruptedLock.Enter(_readerCleanup)) return string.Join("; ", _readerCleanup); }
        }
#endif

        [Conditional("DEBUG"), Conditional("TESTING")]
        private void NoteReaderCleanup(string outcome)
        {
#if DEBUG || TESTING
            using (UninterruptedLock.Enter(_readerCleanup))
            {
                if (_readerCleanup.Count == ReaderCleanupHistory) _readerCleanup.RemoveAt(0);
                _readerCleanup.Add(outcome);
            }
#endif
        }

        [Conditional("DEBUG"), Conditional("TESTING")]
        private void NoteFinalCloseErrors(List<Exception> errors)
        {
#if DEBUG || TESTING
            if (errors == null || errors.Count == 0) return;
            var messages = new List<string>();
            foreach (var error in errors) messages.Add(error.GetType().Name + ": " + error.Message);
            this.NoteReaderCleanup("final-close-errors: " + string.Join(" | ", messages));
#endif
        }
    }
}
