using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {

        private static readonly ArrayPool<byte> _bufferPool = ArrayPool<byte>.Shared;

        /// <summary>
        /// If Upgrade=true, run this before open Disk service
        /// </summary>
        private void TryUpgrade()
        {
            // Only v7 requires a rebuild. Ordinary v8 files remain compatible.
            // An explicit upgrade runs before the requested read-only connection is opened.
            if (!RequiresUpgrade(_settings)) return;

            RefuseLogOfUpgrade(_settings);
            using var structural = new StructuralScope(_settings.CoordinationSignals);
            this.Recovery(_settings.Collation);
        }

        /// <summary>
        /// A LiteDB 4.x database has no log, and the upgrade moves the one beside it away or empties the caller's log stream. Its commits are those of
        /// another database, so they get the refusal of every other open (D-44, #2785).
        /// </summary>
        private static void RefuseLogOfUpgrade(EngineSettings settings)
        {
            if (settings.LogStream is Stream caller && caller.Length != 0)
            {
                var position = caller.Position;
                try
                {
                    if (ForeignWal.HoldsCommits(caller)) throw RefusedUpgrade("the log stream holds committed transactions", "the log stream");
                }
                finally { caller.Position = position; }
            }
            var name = FileHelper.GetLogFile(settings.Filename);
            if (!FileHelper.ExistsOrThrow(name)) return;
            using (var log = new FileStream(name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                if (!ForeignWal.HoldsCommits(log)) return;
            throw RefusedUpgrade("the log file '" + Path.GetFileName(name) + "' beside it holds committed transactions, or is a database of its own", "that file");
        }

        private static LiteException RefusedUpgrade(string reason, string log)
        {
            Reachability.Sometimes("refusal:orphaned-wal");
            return new LiteException(LiteException.INVALID_DATABASE, "Cannot upgrade this database: {0}. A LiteDB 4.x database has no log, so " +
                "they are those of another database. Nothing was changed. Keep both, put a copy of {1} in a safe place, and upgrade without it.", reason, log);
        }

        internal static bool RequiresUpgrade(EngineSettings settings)
        {
            if (!File.Exists(settings.Filename)) return false;

            const int bufferSize = 1024;
            var buffer = _bufferPool.Rent(bufferSize);
            try
            {
                using (var stream = settings.CreateDataFactory(false).GetStream(false, true))
                {
                    if (stream.Read(buffer, 0, bufferSize) < bufferSize) return false;
                }

                return FileReaderV7.IsVersion(buffer);
            }
            finally
            {
                _bufferPool.Return(buffer, true);
            }
        }

        /// <summary>
        /// Upgrade old version of LiteDB into new LiteDB file structure. Returns true if database was completed converted
        /// If database already in current version just return false
        /// </summary>
        [Obsolete("Upgrade your LiteDB v4 datafiles using Upgrade=true in EngineSettings. You can use upgrade=true in connection string.")]
        public static bool Upgrade(string filename, string password = null, Collation collation = null)
        {
            if (filename.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(filename));
            if (!File.Exists(filename)) return false;

            var settings = new EngineSettings
            {
                Filename = filename,
                Password = password,
                Collation = collation,
                Upgrade = true
            };

            using (var db = new LiteEngine(settings))
            {
                // database are now converted to v5
            }

            return true;
        }
    }
}
