using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// D-32(b), macOS FAT and exFAT only. Their file IDs are stable while a file has data, also across a rename, but
    /// an empty file has a provisional ID that changes when it gets its first cluster. Admission is keyed by the file
    /// ID there too, so no opener may key the real ID of a database whose creator still holds the provisional one.
    /// One lock file per directory, <c>.litedb-admission/creating.lock</c>, orders them: an admission that finds the
    /// database empty holds it exclusively until the database has data and the creator's admission lock file is
    /// renamed to the real ID (<see cref="DatabaseFileLock.Settle"/>); every other admission holds it shared while it
    /// reads the ID and opens its lock file. Both waits are bounded; a creator that dies releases it with its
    /// descriptor. Within one process, an exclusive hold covers every admission in the directory: they are ordered by
    /// <see cref="NativeAdmission.Gate"/> instead.
    /// </summary>
    internal static class DatabaseCreationGate
    {
        internal const string Name = "creating";
        internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
        private static readonly Dictionary<string, Holder> Exclusive = new Dictionary<string, Holder>(StringComparer.Ordinal);

        private sealed class Holder
        {
            internal SafeFileHandle Handle;
            internal int Count;
        }

        private static volatile int _held;

        /// <summary>True when this process holds any creation gate: a provisional admission may need settling.</summary>
        internal static bool Any => _held > 0;

        /// <summary>True when this process holds the directory's gate exclusively.</summary>
        internal static bool HeldHere(string database)
        {
            lock (Exclusive) return Exclusive.ContainsKey(Directory(database));
        }

        /// <summary>
        /// The gate held shared, for the caller to dispose once its lock file is open; null when this process holds
        /// it exclusively, or when a read-only opener cannot open it (an unwritable directory: no creator can make a
        /// database there either).
        /// </summary>
        internal static IDisposable EnterShared(string database, bool readOnly)
        {
            if (HeldHere(database)) return null;
            SafeFileHandle handle;
            try { handle = DatabaseLockFile.Open(database, Name, readOnly); }
            catch (Exception error) when (readOnly && DatabaseLockFile.IsPermissionFailure(error)) { return null; }
            try
            {
                if (!Acquire(handle, exclusive: false, () => HeldHere(database))) { handle.Dispose(); return null; }
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        /// <summary>Holds the gate exclusively for a database about to be created, until <see cref="ExitExclusive"/>.</summary>
        internal static void EnterExclusive(string database)
        {
            var directory = Directory(database);
            lock (Exclusive)
            {
                if (Exclusive.TryGetValue(directory, out var held))
                {
                    held.Count++;
                    return;
                }
            }
            var handle = DatabaseLockFile.Open(database, Name, readOnly: false);
            try
            {
                Acquire(handle, exclusive: true, () => false);
                lock (Exclusive)
                {
                    Exclusive.Add(directory, new Holder { Handle = handle, Count = 1 });
                    _held = Exclusive.Count;
                }
            }
            catch { handle.Dispose(); throw; }
        }

        internal static void ExitExclusive(string database)
        {
            var directory = Directory(database);
            SafeFileHandle release = null;
            lock (Exclusive)
            {
                if (!Exclusive.TryGetValue(directory, out var held)) return;
                if (--held.Count == 0)
                {
                    Exclusive.Remove(directory);
                    _held = Exclusive.Count;
                    release = held.Handle;
                }
            }
            // Closing the only descriptor of this lock file releases the lock.
            release?.Dispose();
        }

        // Polls without waiting in the kernel: a wait that holds the process's admission gate must stay bounded.
        private static bool Acquire(SafeFileHandle handle, bool exclusive, Func<bool> skip)
        {
            var clock = Stopwatch.StartNew();
            for (var attempt = 0; ; attempt++)
            {
                if (DatabaseFileLock.TryLockWhole(handle, exclusive)) return true;
                if (skip()) return false;
                if (clock.Elapsed >= Wait)
                    throw DatabaseFileLock.Busy("A database in this directory is being created by another process; retry opening.");
                Thread.Sleep(Math.Min(1 + attempt, 20));
            }
        }

        private static string Directory(string database) => Path.GetDirectoryName(database);
    }
}
