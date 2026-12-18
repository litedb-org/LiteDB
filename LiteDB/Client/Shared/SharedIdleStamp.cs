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
    /// the files at the path still match it. Q2 (owner decision 2026-12-17): a
    /// connection that opted out of durable commits may go idle with WAL content.
    /// That content is synced (the quiet fence proves its last writer published it,
    /// and a mapped writer publishes only after a sync), and the stamp then also
    /// covers the WAL: identity, length, times and its first and last page, whose
    /// frame trailers carry the salt. Any difference in what is compared is a mismatch,
    /// never a reuse; data pages after the first 16 KiB and WAL pages between the first
    /// and last are not read, so an external same-length rewrite of only those within one
    /// timestamp tick is not seen (docs/shared-one-file-linger.md, "What the stamp compares").
    /// Coordinated peers always move a content word. Identity alone cannot see an in-place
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
        private readonly string _data, _shm, _changed;
        private readonly DateTime _modified;
        private readonly byte[] _header;
        // Null for an empty or absent WAL: then the files must still show an empty WAL.
        private readonly LogProbe _log;

        /// <summary>The participant went idle with synced WAL content: its drain completes the data file.</summary>
        internal bool HasLog => _log != null;

        private SharedIdleStamp(Words words, Probe files)
        {
            _words = words;
            _data = files.Data;
            _shm = files.Shm;
            _length = files.Length;
            _modified = files.Modified;
            _changed = files.Changed;
            _header = files.Header;
            _log = files.Log;
        }

        /// <summary>Null unless the participant may linger. No caller gate is held: this reads files.</summary>
        /// <param name="table">The participant.</param>
        /// <param name="allowLog">The parking connection opted out of durable commits (Q2): WAL content
        /// that the quiet fence proves synced does not refuse the stamp; it is stamped too.</param>
        internal static SharedIdleStamp TryCapture(SharedMemoryReaderTable table, bool allowLog = false)
        {
            try
            {
                var map = table.Authority.Map;
                if (!Quiet(map, out var words)) return Refuse();
                var settings = table.Settings;
                // Caller streams are not the files at the path: never linger on them.
                if (!NativeAdmission.IsFile(settings)) return Refuse();
                var files = Probe.Read(settings, "capture", withLog: allowLog);
                if (!files.LogEmpty && (!allowLog || files.Log == null)) return Refuse();
                if (files.Data != table.Admission.Identity || files.Shm != table.Authority.Locks.Identity)
                    return Refuse();
                if (!Checksummed(settings, files)) return Refuse();
                // A writer that began during the reads may have changed what was read.
                if (!Quiet(map, out var after) || !after.Equals(words)) return Refuse();
                Reachability.Sometimes("situation:linger-stamp-captured");
                if (files.Log != null) Reachability.Sometimes("situation:linger-stamp-captured-with-log");
                return new SharedIdleStamp(words, files);
            }
            catch (Exception)
            {
                // Any failure, expected (I/O) or not, means "do not linger". Release() must
                // still drop its reference, so nothing may escape from here.
                return Refuse();
            }
        }

        /// <summary>Idle entry, under the participant gate: no writer now and no content change since the stamp.</summary>
        internal bool StillQuiet(SharedMemoryMap map) => Quiet(map, out var words) && words.Equals(_words);

        // Reuse: content unchanged. A peer that only holds tenure (or attaches) changes no content.
        internal bool SameContent(SharedMemoryMap map) => new Words(map).Equals(_words);

        /// <summary>Compare the files at the path with the stamp. No caller gate is held.</summary>
        internal SharedIdleMismatch Validate(SharedMemoryReaderTable table)
        {
            try
            {
                Stage("validating", null);
                var map = table.Authority.Map;
                if (!this.SameContent(map)) return Coordinated();
                try
                {
                    Stage("probing", null);
                    var files = Probe.Read(table.Settings, "validate", withLog: _log != null);
                    if (this.SameLog(files) && files.Data == _data && files.Shm == _shm && files.Length == _length &&
                        files.Modified == _modified && files.Changed == _changed && files.Header.AsSpan().SequenceEqual(_header))
                    {
                        Reachability.Sometimes("situation:linger-stamp-valid");
                        return SharedIdleMismatch.None;
                    }
                }
                catch (Exception) { /* A probe that cannot be read is a difference like any other. */ }
                // A coordinated writer that started after the words were read explains the
                // difference: its commit is finished through final close, not left behind.
                return Quiet(map, out var now) && now.Equals(_words) ? Foreign() : Coordinated();
            }
            catch (Exception)
            {
                // Any failure, expected (I/O) or not, is a foreign mismatch: a drain that
                // began must always reach CloseResources, or the participant stays closing.
                return Foreign();
            }
        }

        // An empty stamp needs an empty WAL; a WAL stamp needs the same WAL, byte for byte at both ends.
        private bool SameLog(Probe files)
        {
            if (_log == null) return files.LogEmpty;
            if (files.LogEmpty || files.Log == null) return false;
            if (_log.Equals(files.Log)) return true;
            Reachability.Sometimes("refusal:linger-log-stamp-mismatch");
            return false;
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
        private static bool Checksummed(EngineSettings settings, Probe files)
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

        /// <summary>The WAL a probe found: identity, length, times, first and last page.</summary>
        internal sealed class LogProbe : IEquatable<LogProbe>
        {
            internal string Identity, Changed;
            internal long Length;
            internal DateTime Modified;
            internal byte[] Edges;

            internal static LogProbe Read(string path)
            {
                using var log = DatabaseFileIdentity.Open(path, readOnly: true, create: false);
                var probe = new LogProbe
                {
                    Identity = DatabaseFileIdentity.Read(log),
                    Length = RandomAccess.GetLength(log),
                    Modified = File.GetLastWriteTimeUtc(log),
                    Changed = DatabaseFileIdentity.ChangeTime(log)
                };
                // The first and the last physical page: every frame trailer carries the WAL salt, which
                // each truncation rotates, and an encrypted WAL starts with its fixed preamble.
                var first = (int)Math.Min(PAGE_SIZE, probe.Length);
                var lastStart = Math.Max(first, probe.Length - PAGE_SIZE);
                var edges = new byte[first + (int)(probe.Length - lastStart)];
                ReadAll(log, edges.AsSpan(0, first), 0);
                ReadAll(log, edges.AsSpan(first), lastStart);
                probe.Edges = edges;
                return probe;
            }

            private static void ReadAll(Microsoft.Win32.SafeHandles.SafeFileHandle handle, Span<byte> buffer, long offset)
            {
                var read = 0;
                while (read < buffer.Length)
                {
                    var count = RandomAccess.Read(handle, buffer.Slice(read), offset + read);
                    if (count == 0) throw new EndOfStreamException("The WAL is shorter than its probed length.");
                    read += count;
                }
            }

            public bool Equals(LogProbe other) => other != null && Identity == other.Identity && Length == other.Length &&
                Modified == other.Modified && Changed == other.Changed && Edges.AsSpan().SequenceEqual(other.Edges);
            public override bool Equals(object obj) => this.Equals(obj as LogProbe);
            public override int GetHashCode() => HashCode.Combine(Identity, Length);
        }

        /// <summary>What one probe of the files at the path found.</summary>
        internal sealed class Probe
        {
            internal bool LogEmpty;
            internal string Data, Shm, Changed;
            internal long Length;
            internal DateTime Modified;
            internal byte[] Header;
            // Probed only when asked and the WAL has content.
            internal LogProbe Log;

            internal static Probe Read(EngineSettings settings, string stage, bool withLog = false)
            {
                var filename = settings.Filename;
                var files = new Probe();
                // WAL truncation's one definition of empty: an emptied encrypted log keeps its preamble.
                files.LogEmpty = settings.SharedLogIsEmpty();
                if (withLog && !files.LogEmpty) files.Log = LogProbe.Read(FileHelper.GetLogFile(filename));
                using (var data = DatabaseFileIdentity.Open(filename, readOnly: true, create: false))
                {
                    files.Data = DatabaseFileIdentity.Read(data);
                    files.Length = RandomAccess.GetLength(data);
                    files.Modified = File.GetLastWriteTimeUtc(data);
                    files.Changed = DatabaseFileIdentity.ChangeTime(data);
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
                Stage(stage, files);
                return files;
            }
        }

#if DEBUG || TESTING
        /// <summary>Test injector: "validating" before a validation reads anything and "probing" after it read the
        /// content words (probe null); "capture" or "validate" after each probe of the files, to fail it or change one field.</summary>
        internal static Action<string, Probe> IdleStampStage;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void Stage(string stage, Probe probe)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("IdleStampStage");
            IdleStampStage?.Invoke(stage, probe);
#endif
        }
    }
}
#endif
