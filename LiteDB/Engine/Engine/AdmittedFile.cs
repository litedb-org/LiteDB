using System;
using System.IO;
using LiteDB.Client.Shared;

namespace LiteDB.Engine
{
    // Shared engines only: they carry the native admission of the database file (EngineSettings.SharedAdmission).
    // 5.0.21 opened the file for every Shared operation, so it followed a file that was replaced or deleted. An
    // engine kept between operations has the old file open, and nobody would see what it confirms there.
    public partial class LiteEngine
    {
        // The key of the file this engine opened. The admission can move to another file under a running engine: another
        // legacy Shared connection of the process followed a replacement (NativeAdmission.FollowFile). Taken before the
        // files are opened, and again after an upgrade or a rebuild installed another file.
        private string _admittedFile;

        /// <summary>
        /// Refuse to go on when the file at the database path is not the admitted one any more: this engine then
        /// stops, so that nothing more is written, and its open transactions are discarded. Checked before a
        /// commit is confirmed, before a checkpoint or a rebuild, when the engine opens and before a kept one
        /// is used again. A replacement after the check is one after the commit.
        /// </summary>
        internal void RequireAdmittedFile()
        {
            if (_sharedAdmission == null || _sharedAdmission.IsFileAtPath(_admittedFile)) return;
            var error = _sharedAdmission.FileReplaced();
            var context = TransactionContext.For(this);
            if (context != null) context.Outcome = LiteTransactionState.Failed;
            _state?.Stop(error);
            throw error;
        }

        /// <summary>
        /// The database path does not name the admitted file, or that cannot be told. The log at that path may
        /// belong to another database then: a close neither checkpoints nor deletes it.
        /// </summary>
        internal bool AdmittedFileReplaced
        {
            get
            {
                if (_sharedAdmission == null) return false;
                try { return !_sharedAdmission.IsFileAtPath(_admittedFile); }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return true; }
            }
        }
    }
}
