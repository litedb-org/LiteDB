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
        /// A LiteDB 4.x database has no log, and the upgrade moves the one beside it away. Its commits are those of
        /// another database, so they get the refusal of every other open (D-44, #2785).
        /// </summary>
        private static void RefuseLogOfUpgrade(EngineSettings settings)
        {
            var name = FileHelper.GetLogFile(settings.Filename);
            if (!FileHelper.ExistsOrThrow(name)) return;
            using (var log = new FileStream(name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                if (!ForeignWal.HoldsCommits(log)) return;
            Reachability.Sometimes("refusal:orphaned-wal");
            throw new LiteException(LiteException.INVALID_DATABASE, "Cannot upgrade this database: the log file '{0}' beside it holds " +
                "committed transactions, or is a database of its own. A LiteDB 4.x database has no log file, so they are those of another " +
                "database. Neither file was changed. Keep both, move that file to a safe place, and upgrade again.", Path.GetFileName(name));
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
