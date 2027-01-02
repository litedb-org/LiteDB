using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Internal database pragmas persisted inside header page
    /// </summary>
    internal class EnginePragmas
    {
        // pragma reserved area: 76-190 (115 bytes)

        public const int P_USER_VERSION = 76; // 76-79 (4 bytes)
        public const int P_COLLATION_LCID = 80; // 80-83 (4 bytes)
        public const int P_COLLATION_SORT = 84; // 84-87 (4 bytes)
        public const int P_TIMEOUT = 88; // 88-91 (4 bytes)
        // 92-95 (4 bytes). Releases 5.0.0 to 5.0.5 stored LIMIT_SIZE here and later 5.x releases left it behind,
        // so these bytes are a stamp only in files with an index order revision.
        public const int P_COLLATION_STAMP = 92;
        public const int P_UTC_DATE = 96; // 96-96 (1 byte)
        public const int P_CHECKPOINT = 97; // 97-100 (4 bytes)
        public const int P_LIMIT_SIZE = 101; // 101-108 (8 bytes)
        public const int P_INDEX_ORDER_VERSION = 165; // 165 (1 byte)
        // Raise this when stored keys no longer match what the engine computes. Revision 1 introduced the
        // current key order; revision 2 changed keys of some index expressions (#3191);
        // revision 3 made the keys of DateTime.MinValue and MaxValue independent of the time zone,
        // and corrects date keys, and their order, that earlier revisions took from local times.
        internal const byte INDEX_ORDER_VERSION = 3;
        internal const byte INDEX_ORDERED_VERSION = 1;

        // Every CompareOptions flag of every runtime, NumericOrdering of .NET 10 included
        private const int KNOWN_COMPARE_OPTIONS = 0x7000003F;
        private const CompareOptions NUMERIC_ORDERING = (CompareOptions)0x20;

        // Longest wait that the locks accept, in seconds: they count milliseconds in an int.
        private const int MAX_TIMEOUT = int.MaxValue / 1000;

        // Earlier versions stored values that Validate refuses. They are read as the nearest valid one, also
        // by a rebuild, which sets them again.
        internal static int StoredTimeout(BufferSlice buffer) => Math.Max(1, Math.Min(buffer.ReadInt32(P_TIMEOUT), MAX_TIMEOUT));

        internal static int StoredCheckpoint(BufferSlice buffer) => Math.Max(0, buffer.ReadInt32(P_CHECKPOINT));

        internal static long StoredLimitSize(BufferSlice buffer)
        {
            // Zero: the file never stored a limit here (releases 5.0.0 to 5.0.5).
            var limit = buffer.ReadInt64(P_LIMIT_SIZE);
            return limit == 0 ? long.MaxValue : Math.Max(limit, 4 * PAGE_SIZE);
        }

        /// <summary>
        /// Internal user version control to detect database changes
        /// </summary>
        public int UserVersion { get; private set; } = 0;

        /// <summary>
        /// Define collation for this database. Value will be persisted on disk at first write database. After this, there is no change of collation
        /// </summary>
        public Collation Collation { get; private set; } = Collation.Default;

        /// <summary>
        /// Timeout for waiting unlock operations (default: 1 minute)
        /// </summary>
        public TimeSpan Timeout { get; private set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Max limit of datafile (in bytes) (default: MaxValue)
        /// </summary>
        public long LimitSize { get; private set; } = long.MaxValue;

        /// <summary>
        /// Returns date in UTC timezone from BSON deserialization (default: false == LocalTime)
        /// </summary>
        public bool UtcDate { get; private set; } = false;

        /// <summary>
        /// When LOG file gets larger than checkpoint size (in pages), do a soft checkpoint (and also do a checkpoint at shutdown)
        /// Checkpoint = 0 means there's no auto-checkpoint nor shutdown checkpoint
        /// (a stream database without a log stream still gets the latter, see DiskService.CommitsEndWithEngine)
        /// </summary>
        public int Checkpoint { get; private set; } = 1000;

        private readonly Dictionary<string, Pragma> _pragmas;
        private bool _isDirty = false;
        private bool _newFile = true;
        internal uint CollationStamp { get; private set; }
        internal byte IndexOrderVersion { get; private set; } = INDEX_ORDER_VERSION;

        /// <summary>
        /// False only for a read-only LegacyIndexScan open of a file still awaiting index
        /// migration: its skip lists follow the old comparer and must not be seeked.
        /// </summary>
        internal bool IndexesOrdered => IndexOrderVersion >= INDEX_ORDERED_VERSION;

        /// <summary>
        /// False while indexes may hold keys that their expressions no longer compute. Queries then
        /// use only indexes on plain member paths, and of these only the ones that <see cref="DateKeys"/> finds current.
        /// </summary>
        internal bool ComputedKeysCurrent => IndexOrderVersion == INDEX_ORDER_VERSION;

        internal IndexDateKeys DateKeys { get; }

        internal void CompleteIndexMigration()
        {
            IndexOrderVersion = INDEX_ORDER_VERSION;
            CollationStamp = CollationFingerprint.Compute(Collation);
            _isDirty = true;
        }
        private readonly HeaderPage _headerPage;

        /// <summary>
        /// Get all pragmas
        /// </summary>
        public IEnumerable<Pragma> Pragmas => _pragmas.Values;

        public EnginePragmas(HeaderPage headerPage)
        {
            _headerPage = headerPage;
            this.DateKeys = new IndexDateKeys(this);

            _pragmas = new Dictionary<string, Pragma>(StringComparer.OrdinalIgnoreCase)
            {
                [Engine.Pragmas.USER_VERSION] = new Pragma
                {
                    Name = Engine.Pragmas.USER_VERSION,
                    Get = () => this.UserVersion,
                    Set = (v) => this.UserVersion = v.AsInt32,
                    Read = (b) => this.UserVersion = b.ReadInt32(P_USER_VERSION),
                    Validate = (v, h) => { _ = v.AsInt32; },
                    Write = (b) => b.Write(this.UserVersion, P_USER_VERSION)
                },
                [Engine.Pragmas.COLLATION] = new Pragma
                {
                    Name = Engine.Pragmas.COLLATION,
                    Get = () => this.Collation.ToString(),
                    Set = (v) => this.Collation = new Collation(v.AsString),
                    Read = (b) =>
                    {
                        try
                        {
                            var sort = b.ReadInt32(P_COLLATION_SORT);
                            if (!IsValid((CompareOptions)sort)) throw new ArgumentException($"Invalid compare options {sort}");
                            this.Collation = new Collation(b.ReadInt32(P_COLLATION_LCID), (CompareOptions)sort);
                            EnsureSupported(this.Collation);
                        }
                        catch (CultureNotFoundException ex)
                        {
                            throw new LiteException(0, ex, "Database collation is unavailable in this globalization runtime. Rebuild in the original environment using Ordinal collation.");
                        }
                        catch (ArgumentException ex)
                        {
                            // No release writes this value, and nothing else in the file tells the collation
                            var damage = StorageDamage.Report(ex, "collation in the file header (open with AutoRebuild and the original Collation to recover the file)");
                            throw HeaderPage.RecoverableDamage(damage, null);
                        }
                    },
                    Validate = (v, h) => { throw new LiteException(0, "Pragma COLLATION is read only. Use Rebuild options."); },
                    Write = (b) =>
                    {
                        b.Write(this.Collation.LCID, P_COLLATION_LCID);
                        b.Write((int)this.Collation.SortOptions, P_COLLATION_SORT);
                    }
                },
                [Engine.Pragmas.TIMEOUT] = new Pragma
                {
                    Name = Engine.Pragmas.TIMEOUT,
                    Get = () => (int)this.Timeout.TotalSeconds,
                    Set = (v) => this.Timeout = TimeSpan.FromSeconds(v.AsInt32),
                    Read = (b) => this.Timeout = TimeSpan.FromSeconds(StoredTimeout(b)),
                    Validate = (v, h) =>
                    {
                        if (v <= 0 || v.AsInt32 <= 0) throw new LiteException(0, "Pragma TIMEOUT must be greater than zero");
                        if (v.AsInt32 > MAX_TIMEOUT) throw new LiteException(0, $"Pragma TIMEOUT must be at most {MAX_TIMEOUT} seconds");
                    },
                    Write = (b) => b.Write((int)this.Timeout.TotalSeconds, P_TIMEOUT)
                },
                [Engine.Pragmas.LIMIT_SIZE] = new Pragma
                {
                    Name = Engine.Pragmas.LIMIT_SIZE,
                    Get = () => this.LimitSize,
                    Set = (v) => this.LimitSize = v.AsInt64,
                    Read = (b) => this.LimitSize = StoredLimitSize(b),
                    Validate = (v, h) =>
                    {
                        if (v < 4 * PAGE_SIZE || v.AsInt64 < 4 * PAGE_SIZE) throw new LiteException(0, "Pragma LIMIT_SIZE must be at least 4 pages (32768 bytes)");
                        if (h != null && v.AsInt64 < (h.LastPageID + 1) * Constants.PAGE_SIZE) throw new LiteException(0, "Pragma LIMIT_SIZE must be greater or equal to the current file size");
                    },
                    Write = (b) => b.Write(this.LimitSize, P_LIMIT_SIZE)
                },
                [Engine.Pragmas.UTC_DATE] = new Pragma
                {
                    Name = Engine.Pragmas.UTC_DATE,
                    Get = () => this.UtcDate,
                    Set = (v) => this.UtcDate = v.AsBoolean,
                    Read = (b) => this.UtcDate = b.ReadBool(P_UTC_DATE),
                    Validate = (v, h) => { _ = v.AsBoolean; },
                    Write = (b) => b.Write(this.UtcDate, P_UTC_DATE)
                },
                [Engine.Pragmas.CHECKPOINT] = new Pragma
                {
                    Name = Engine.Pragmas.CHECKPOINT,
                    Get = () => this.Checkpoint,
                    Set = (v) => this.Checkpoint = v.AsInt32,
                    Read = (b) => this.Checkpoint = StoredCheckpoint(b),
                    Validate = (v, h) => { if (v < 0 || v.AsInt32 < 0) throw new LiteException(0, "Pragma CHECKPOINT must be greater or equal to zero"); },
                    Write = (b) => b.Write(this.Checkpoint, P_CHECKPOINT)
                }
            };

            _isDirty = true;
        }

        /// <summary>CompareInfo refuses an ordinal option together with any other one.</summary>
        private static bool IsValid(CompareOptions sort) =>
            ((int)sort & ~KNOWN_COMPARE_OPTIONS) == 0 &&
            (sort == CompareOptions.Ordinal || !sort.HasFlag(CompareOptions.Ordinal)) &&
            (sort == CompareOptions.OrdinalIgnoreCase || !sort.HasFlag(CompareOptions.OrdinalIgnoreCase));

        /// <summary>.NET 10 can write an option that older runtimes refuse in every comparison.</summary>
        private static void EnsureSupported(Collation collation)
        {
            if (!collation.SortOptions.HasFlag(NUMERIC_ORDERING)) return;

            try
            {
                collation.Compare("1", "2");
            }
            catch (ArgumentException ex)
            {
                throw new LiteException(0, ex, "Database collation '{0}' is unavailable in this .NET runtime. Open the file with .NET 10 or later.", collation);
            }
        }

        public EnginePragmas(BufferSlice buffer, HeaderPage headerPage)
            : this(headerPage)
        {
            foreach(var pragma in _pragmas.Values)
            {
                pragma.Read(buffer);
            }

            this.IndexOrderVersion = buffer[HeaderPage.P_FILE_VERSION] >= HeaderPage.INDEX_FILE_VERSION ? buffer.ReadByte(P_INDEX_ORDER_VERSION) : (byte)0;
            // Every writer of stamps also writes a revision. Without one (legacy files, and files whose index
            // migration was interrupted) the indexes are not trusted anyway: they are migrated or scanned.
            this.CollationStamp = this.IndexOrderVersion == 0 ? 0 : buffer.ReadUInt32(P_COLLATION_STAMP);
            _newFile = false;
            _isDirty = false;
        }

        public void UpdateBuffer(BufferSlice buffer)
        {
            if (_isDirty == false) return;

            foreach(var pragma in _pragmas)
            {
                pragma.Value.Write(buffer);
            }

            if (_newFile) this.CollationStamp = CollationFingerprint.Compute(this.Collation);
            buffer.Write(this.CollationStamp, P_COLLATION_STAMP);
            buffer.Write(this.IndexOrderVersion, P_INDEX_ORDER_VERSION);
            _isDirty = false;
        }

        public BsonValue Get(string name)
        {
            if (_pragmas.TryGetValue(name, out var pragma))
            {
                return pragma.Get();
            }

            throw new LiteException(0, $"Pragma `{name}` not exist");
        }

        public void Set(string name, BsonValue value, bool validate)
        {
            if (_pragmas.TryGetValue(name, out var pragma))
            {
                if (validate)
                    pragma.Validate(value, _headerPage);

                pragma.Set(value);

                _isDirty = true;
            }
            else
            {
                throw new LiteException(0, $"Pragma `{name}` not exist");
            }
        }

        /// <summary>
        /// Refuse a value that <see cref="Set"/> could not store, by the conversion it uses: Set runs while the
        /// transaction commits, where an error stops the engine.
        /// </summary>
        public void Validate(string name, BsonValue value)
        {
            if (_pragmas.TryGetValue(name, out var pragma))
            {
                pragma.Validate(value, _headerPage);
                return;
            }
            throw new LiteException(0, $"Pragma `{name}` not exist");
        }
    }
}
