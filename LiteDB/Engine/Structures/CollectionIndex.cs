using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal class CollectionIndex
    {
        /// <summary>
        /// Slot index [0-255] used in all index nodes
        /// </summary>
        public byte Slot { get; internal set; }

        /// <summary>
        /// Indicate index type: 0 = SkipList (reserved for future use)
        /// </summary>
        public byte IndexType { get; }

        /// <summary>
        /// Index name
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Get index expression (path or expr)
        /// </summary>
        public string Expression { get; }

        /// <summary>
        /// Get BsonExpression from Expression. The instance can be shared with other index
        /// definitions of the same expression, so it must only be read and executed.
        /// </summary>
        public BsonExpression BsonExpr
        {
            get
            {
                var expression = Volatile.Read(ref _bsonExpr);
                if (expression != null) return expression;
                expression = ParseStored(this.Name, this.Expression);
                return Interlocked.CompareExchange(ref _bsonExpr, expression, null) ?? expression;
            }
        }

        private BsonExpression _bsonExpr;
        private int _localDates; // 0 = not checked yet, 1 = no, 2 = yes

        private int _readsParameters; // 0 = not checked yet, 1 = no, 2 = yes

        /// <summary>
        /// The expression uses a parameter, which was null for every key. A query passes a value for it, so the keys do
        /// not belong to its expression, although both have the same text.
        /// </summary>
        public bool ReadsParameters
        {
            get
            {
                if (_readsParameters == 0) _readsParameters = this.Expression.IndexOf('@') >= 0 && BsonExpression.ReadsParameters(this.BsonExpr) ? 2 : 1;

                return _readsParameters == 2;
            }
        }

        /// <summary>
        /// Get the keys of a document that a caller is about to write
        /// </summary>
        public IEnumerable<BsonValue> GetKeys(BsonDocument doc, Collation collation) =>
            this.BsonExpr.GetIndexKeys(this.AsStored(doc), collation);

        /// <summary>
        /// Get the only key of such a document, if the expression always gives one
        /// </summary>
        public bool TryGetSingleKey(BsonDocument doc, Collation collation, out BsonValue key) =>
            this.BsonExpr.TryGetSingleIndexKey(this.AsStored(doc), collation, out key);

        /// <summary>
        /// A document that a caller is about to write, as this index has to read it. The result must be what the stored
        /// document gives when the index is built again, so an expression that computes with dates gets local ones, as if
        /// they had been read from the file. The caller's own can be UTC, or a local time that summer time skips.
        /// </summary>
        public BsonDocument AsStored(BsonDocument doc)
        {
            if (_localDates == 0) _localDates = IndexDateKind.IsIrrelevant(this.BsonExpr) ? 1 : 2;

            return _localDates == 1 ? doc : doc.WithStoredDates().AsDocument;
        }

        /// <summary>An index is created only from an expression that parses, so stored text that does not is damage.</summary>
        private static BsonExpression ParseStored(string name, string expression)
        {
            try
            {
                return BsonExpression.CreateShared(expression);
            }
            catch (Exception ex) when (ex is LiteException { StackExhausted: false } || StorageDamage.IsDecodeFailure(ex))
            {
                throw StorageDamage.Report(ex, $"expression of index '{name}'");
            }
        }

        /// <summary>
        /// Indicate if this index has distinct values only
        /// </summary>
        public bool Unique { get; }

        /// <summary>
        /// The writer stores only 0 or 1 for <see cref="Unique"/>. Another value also shows that a damaged byte ended the
        /// name or the expression early, because the rest of the text follows then.
        /// </summary>
        internal bool HasValidUnique { get; } = true;

        /// <summary>
        /// Head page address for this index
        /// </summary>
        public PageAddress Head { get; set; }

        /// <summary>
        /// A link pointer to tail node
        /// </summary>
        public PageAddress Tail { get; set; }

        /// <summary>
        /// Reserved byte (old max level)
        /// </summary>
        public byte Reserved { get; set; } = 1;

        // The old max-level byte is read/written but otherwise unused. Bit 7 is
        // meaningful only for vector indexes; older binaries preserve this byte
        // but do not enforce the signal. Stop old writers before rebuilding.
        internal bool VectorRepairDeferred
        {
            get => this.IndexType == 1 && (this.Reserved & 0x80) != 0;
            set => this.Reserved = (byte)(value ? this.Reserved | 0x80 : this.Reserved & 0x7f);
        }

        /// <summary>
        /// Free index page linked-list (all pages here must have at least 600 bytes)
        /// </summary>
        public uint FreeIndexPageList;

        /// <summary>
        /// Returns if this index slot is empty and can be used as new index
        /// </summary>
        public bool IsEmpty
        {
            get { return string.IsNullOrEmpty(this.Name); }
        }

        public CollectionIndex(byte slot, byte indexType, string name, string expr, bool unique)
        {
            this.Slot = slot;
            this.IndexType = indexType;
            this.Name = name;
            this.Expression = expr;
            this.Unique = unique;
            this.FreeIndexPageList = uint.MaxValue;

            _bsonExpr = BsonExpression.Create(expr, BsonExpression.IndexParameters);
        }

        public CollectionIndex(BufferReader reader)
        {
            this.Slot = reader.ReadByte();
            this.IndexType = reader.ReadByte();
            this.Name = reader.ReadCString();
            this.Expression = reader.ReadCString();
            var unique = reader.ReadByte();
            this.Unique = unique != 0;
            this.HasValidUnique = unique <= 1;
            this.Head = reader.ReadPageAddress(); // 5
            this.Tail = reader.ReadPageAddress(); // 5
            this.Reserved = reader.ReadByte(); // 1
            this.FreeIndexPageList = reader.ReadUInt32(); // 4

            // Ordinary reads plan against the canonical text and use existing index
            // keys. Parse the expression only when writes or vector evaluation need it.
        }

        public void UpdateBuffer(BufferWriter writer)
        {
            writer.Write(this.Slot);
            writer.Write(this.IndexType);
            writer.WriteCString(this.Name);
            writer.WriteCString(this.Expression);
            writer.Write(this.Unique);
            writer.Write(this.Head);
            writer.Write(this.Tail);
            writer.Write(this.Reserved);
            writer.Write(this.FreeIndexPageList);
        }

        /// <summary>
        /// Get index collection size used in CollectionPage
        /// </summary>
        public static int GetLength(CollectionIndex index)
        {
            return GetLength(index.Name, index.Expression);
        }

        /// <summary>
        /// Get index collection size used in CollectionPage
        /// </summary>
        public static int GetLength(string name, string expr)
        {
            return
                1 + // Slot
                1 + // IndexType
                StringEncoding.UTF8.GetByteCount(name) + 1 + // Name + \0
                StringEncoding.UTF8.GetByteCount(expr) + 1 + // Expression + \0
                1 + // Unique
                PageAddress.SIZE + // Head
                PageAddress.SIZE + // Tail
                1 + // MaxLevel
                4; // FreeListPage
        }
    }
}
