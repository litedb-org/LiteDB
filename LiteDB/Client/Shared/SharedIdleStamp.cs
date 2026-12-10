#if NET8_0_OR_GREATER
using System;
using System.IO;
using LiteDB.Engine;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Client.Shared
{
    internal enum SharedIdleMismatch { None, Coordinated, Foreign }

    /// <summary>
    /// Proof that a participant went idle on a clean database: no writer tenure, an
    /// empty or absent WAL, a checksummed data file. Everything retained across the
    /// idle interval (read cache, protected snapshot, mapping) is reused only while
    /// the files at the path still match it. Identity alone cannot see an in-place
    /// overwrite; the logical header page carries the WAL salt that every truncation
    /// rotates. For an encrypted file the physical first page is a preamble written
    /// once per database, so the stamp also covers the encrypted logical header page.
    /// A stamp that cannot be read is never a match.
    /// </summary>
    internal sealed class SharedIdleStamp
    {
        // Content words only: committed version and the structural, reuse and reset
        // epochs. A writable attach elsewhere moves the tenure epoch and fence without
        // changing content, so those are checked only as "no writer now".
        private readonly Words _words;
        private readonly long _length;
        private readonly string _data, _shm;
        private readonly DateTime _modified;
        private readonly byte[] _header;

        private SharedIdleStamp(Words words, Files files)
        {
            _words = words;
            _data = files.Data;
            _shm = files.Shm;
            _length = files.Length;
            _modified = files.Modified;
            _header = files.Header;
        }

        /// <summary>Null unless the participant may linger. No caller gate is held: this reads files.</summary>
        internal static SharedIdleStamp TryCapture(SharedMemoryReaderTable table)
        {
            try
            {
                var map = table.Authority.Map;
                if (!Quiet(map, out var words)) return Refuse();
                var settings = table.Settings;
                // Caller streams are not the files at the path: never linger on them.
                if (!NativeAdmission.IsFile(settings)) return Refuse();
                var files = Files.Read(settings.Filename, "capture");
                if (files == null) return Refuse();
                if (files.Data != table.Admission.Identity || files.Shm != table.Authority.Locks.Identity)
                    return Refuse();
                if (!Checksummed(settings, files)) return Refuse();
                // A writer that began during the reads may have changed what was read.
                if (!Quiet(map, out var after) || !after.Equals(words)) return Refuse();
                Reachability.Sometimes("situation:linger-stamp-captured");
                return new SharedIdleStamp(words, files);
            }
            catch (Exception error) when (Unreadable(error))
            {
                return Refuse();
            }
        }

        /// <summary>Idle entry, under the participant gate: no writer now and no content change since the stamp.</summary>
        internal bool StillQuiet(SharedMemoryMap map) => Quiet(map, out var words) && words.Equals(_words);

        // Reuse: content unchanged. A peer that only holds tenure (or attaches) changes no content.
        private bool SameContent(SharedMemoryMap map) => new Words(map).Equals(_words);

        /// <summary>Compare the files at the path with the stamp. No caller gate is held.</summary>
        internal SharedIdleMismatch Validate(SharedMemoryReaderTable table)
        {
            try
            {
                if (!this.SameContent(table.Authority.Map)) return Coordinated();
                var files = Files.Read(table.Settings.Filename, "validate");
                if (files == null) return Foreign();
                if (files.Data != _data) return Foreign();
                if (files.Shm != _shm) return Foreign();
                if (files.Length != _length || files.Modified != _modified || !files.Header.AsSpan().SequenceEqual(_header))
                    return Foreign();
                Reachability.Sometimes("situation:linger-stamp-valid");
                return SharedIdleMismatch.None;
            }
            catch (Exception error) when (Unreadable(error))
            {
                return Foreign();
            }
        }

        private readonly struct Words : IEquatable<Words>
        {
            internal readonly long Committed, Structural, Reuse, Reset;
            internal Words(SharedMemoryMap map)
            {
                Committed = map.Load(SharedMemoryLayout.CommittedVersion);
                Structural = map.Load(SharedMemoryLayout.StructuralEpoch);
                Reuse = map.Load(SharedMemoryLayout.ReuseEpoch);
                Reset = map.Load(SharedMemoryLayout.ResetEpoch);
            }
            public bool Equals(Words other) => Committed == other.Committed && Structural == other.Structural &&
                Reuse == other.Reuse && Reset == other.Reset;
            public override bool Equals(object obj) => obj is Words other && this.Equals(other);
            public override int GetHashCode() => HashCode.Combine(Committed, Structural, Reuse, Reset);
        }

        // Content words, read only while no writer or recovery owner is present and the
        // fence is even: an odd fence or a set owner means content may be changing now.
        private static bool Quiet(SharedMemoryMap map, out Words words)
        {
            words = new Words(map);
            return (map.Load(SharedMemoryLayout.Control + 8) & 1) == 0 && map.Load(SharedMemoryLayout.WriterOwner) == 0 &&
                map.Load(SharedMemoryLayout.RecoveryOwner) == 0;
        }

        /// <summary>
        /// The WAL-salt marker of the logical header page. An encrypted header is read
        /// through the engine's own decrypting stream; the stream is read-only.
        /// </summary>
        private static bool Checksummed(EngineSettings settings, Files files)
        {
            var header = files.Header;
            if (header.Length < PAGE_SIZE) return false;
            if (settings.Password != null)
            {
                header = new byte[PAGE_SIZE];
                using var file = new FileStream(settings.Filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var aes = new AesStream(settings.Password, file, allowRecovery: false);
                aes.Position = 0;
                aes.ReadRequired(header, 0, PAGE_SIZE);
            }
            return BitConverter.ToUInt32(header, WalChecksum.MarkerPosition) == WalChecksum.HeaderMarker;
        }

        // Missing, replaced, denied, shared, short or undecryptable: all mean "not the stamped files".
        private static bool Unreadable(Exception error) =>
            error is IOException || error is UnauthorizedAccessException || error is ArgumentException ||
            error is NotSupportedException || error is LiteException || error is System.Security.Cryptography.CryptographicException;

        private static SharedIdleStamp Refuse()
        {
            Reachability.Sometimes("refusal:linger-not-clean");
            return null;
        }

        private static SharedIdleMismatch Coordinated()
        {
            Reachability.Sometimes("refusal:linger-coordinated-mismatch");
            return SharedIdleMismatch.Coordinated;
        }

        private static SharedIdleMismatch Foreign()
        {
            Reachability.Sometimes("refusal:linger-foreign-mismatch");
            return SharedIdleMismatch.Foreign;
        }

        private sealed class Files
        {
            internal string Data, Shm;
            internal long Length;
            internal DateTime Modified;
            internal byte[] Header;

            /// <summary>Null when the WAL has content.</summary>
            internal static Files Read(string filename, string stage)
            {
                Stage(stage);
                var log = new FileInfo(FileHelper.GetLogFile(filename));
                if (log.Exists && log.Length != 0) return null;
                var files = new Files();
                using (var data = DatabaseFileIdentity.Open(filename, readOnly: true, create: false))
                {
                    files.Data = DatabaseFileIdentity.Read(data);
                    files.Length = RandomAccess.GetLength(data);
                    files.Modified = File.GetLastWriteTimeUtc(data);
                    // The first two physical pages: a plain header page, or an encrypted file's
                    // fixed preamble and its encrypted header page. AES-ECB under the preamble's
                    // key is deterministic per block: equal ciphertext means an equal page.
                    var header = new byte[2 * PAGE_SIZE];
                    var read = 0;
                    while (read < header.Length)
                    {
                        var count = RandomAccess.Read(data, header.AsSpan(read), read);
                        if (count == 0) break;
                        read += count;
                    }
                    files.Header = read == header.Length ? header : header.AsSpan(0, read).ToArray();
                }
                using (var shm = DatabaseFileIdentity.Open(SharedMemoryAuthority.PathFor(filename), readOnly: true, create: false))
                    files.Shm = DatabaseFileIdentity.Read(shm);
                return files;
            }
        }

#if DEBUG || TESTING
        /// <summary>Test injector: throw to make the probe of the files fail at "capture" or "validate".</summary>
        internal static Action<string> IdleStampStage;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void Stage(string stage)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("IdleStampStage");
            IdleStampStage?.Invoke(stage);
#endif
        }
    }
}
#endif
