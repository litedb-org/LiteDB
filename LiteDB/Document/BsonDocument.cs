using LiteDB.Engine;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using static LiteDB.Constants;

namespace LiteDB
{
    public class BsonDocument : BsonValue, IDictionary<string, BsonValue>
    {
        public BsonDocument()
            : base(BsonType.Document, new Dictionary<string, BsonValue>(StringComparer.OrdinalIgnoreCase))
        {
        }

        internal static BsonDocument WithCapacity(int capacity)
        {
            return new BsonDocument(new Dictionary<string, BsonValue>(capacity, StringComparer.OrdinalIgnoreCase), true);
        }

        public BsonDocument(ConcurrentDictionary<string, BsonValue> dict)
            : this()
        {
            if (dict == null) throw new ArgumentNullException(nameof(dict));

            foreach(var element in dict)
            {
                this.Add(element);
            }
        }

        public BsonDocument(IDictionary<string, BsonValue> dict)
            : this()
        {
            if (dict == null) throw new ArgumentNullException(nameof(dict));

            foreach (var element in dict)
            {
                this.Add(element);
            }
        }

        internal BsonDocument(Dictionary<string, BsonValue> dict, bool useRawValue)
            : base(BsonType.Document, dict)
        {
            if (dict == null) throw new ArgumentNullException(nameof(dict));
        }

        public new IDictionary<string, BsonValue> RawValue => base.RawValue as IDictionary<string, BsonValue>;

        /// <summary>
        /// Get/Set position of this document inside database. It's filled when used in Find operation.
        /// </summary>
        internal PageAddress RawId { get; set; } = PageAddress.Empty;

        // Query output metadata only; never persisted as a BSON field. It has no effect on a document that reaches the
        // caller, by any way: only a query that creates its objects from the rows looks at it.
        internal bool IsProjectionValue { get; set; }

        /// <summary>Whether a query is creating an object from the value this document wraps, not from the document.</summary>
        internal bool IsUnwrappedByQuery { get; set; }

        /// <summary>
        /// Get/Set a field for document. Fields are case sensitive
        /// </summary>
        public override BsonValue this[string key]
        {
            get
            {
                return this.RawValue.GetOrDefault(key, BsonValue.Null);
            }
            set
            {
                this.RawValue[key] = value ?? BsonValue.Null;
            }
        }

        #region CompareTo

        public override int CompareTo(BsonValue other) => CompareTo(other, Collation.Binary);

        /// <summary>Compare nested values using the supplied collation.</summary>
        public override int CompareTo(BsonValue other, Collation collation)
        {
            // if types are different, returns sort type order
            if (other.Type != BsonType.Document) return base.CompareTo(other, collation);

            var lowStack = NestingGuard.Enter();
            try
            {
                var thisKeys = this.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToArray();
                var thisLength = thisKeys.Length;

                var otherDoc = other.AsDocument;
                var otherKeys = otherDoc.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToArray();
                var otherLength = otherKeys.Length;

                var result = 0;
                var i = 0;
                var stop = Math.Min(thisLength, otherLength);

                for (; 0 == result && i < stop; i++)
                {
                    result = Math.Sign(StringComparer.OrdinalIgnoreCase.Compare(thisKeys[i], otherKeys[i]));
                    if (result == 0) result = this[thisKeys[i]].CompareNestedTo(otherDoc[otherKeys[i]], collation);
                }

                // are different
                if (result != 0) return result;

                // test keys length to check which is bigger
                if (i == thisLength) return i == otherLength ? 0 : -1;

                return 1;
            }
            finally
            {
                if (lowStack) NestingGuard.Exit();
            }
        }

        #endregion

        #region IDictionary

        public ICollection<string> Keys => this.RawValue.Keys;

        public ICollection<BsonValue> Values => this.RawValue.Values;

        public int Count => this.RawValue.Count;

        public bool IsReadOnly => false;

        public bool ContainsKey(string key) => this.RawValue.ContainsKey(key);

        /// <summary>
        /// Get all document elements - Return "_id" as first of all (if exists)
        /// </summary>
        public IEnumerable<KeyValuePair<string, BsonValue>> GetElements()
        {
            if(this.RawValue.TryGetValue("_id", out var id))
            {
                yield return new KeyValuePair<string, BsonValue>("_id", id);
            }

            foreach(var item in this.RawValue.Where(x => !x.Key.Equals("_id", StringComparison.OrdinalIgnoreCase)))
            {
                yield return item;
            }
        }

        public void Add(string key, BsonValue value) => this.RawValue.Add(key, value ?? BsonValue.Null);

        public bool Remove(string key) => this.RawValue.Remove(key);

        public void Clear() => this.RawValue.Clear();

        public bool TryGetValue(string key, out BsonValue value) => this.RawValue.TryGetValue(key, out value);

        public void Add(KeyValuePair<string, BsonValue> item) => this.Add(item.Key, item.Value);

        public bool Contains(KeyValuePair<string, BsonValue> item) => this.RawValue.Contains(item);

        public bool Remove(KeyValuePair<string, BsonValue> item) => this.Remove(item.Key);

        public IEnumerator<KeyValuePair<string, BsonValue>> GetEnumerator() => this.RawValue.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => this.RawValue.GetEnumerator();

        public void CopyTo(KeyValuePair<string, BsonValue>[] array, int arrayIndex)
        {
            ((ICollection<KeyValuePair<string, BsonValue>>)this.RawValue).CopyTo(array, arrayIndex);
        }

        public void CopyTo(BsonDocument other)
        {
            foreach(var element in this)
            {
                other[element.Key] = element.Value;
            }
        }

        #endregion

        private int _length = 0;

        internal override int GetBytesCount(bool recalc)
        {
            if (recalc == false && _length > 0) return _length;

            if (!NestingGuard.HasStack()) return CountDeepContainer(this);

            var length = 5L;

            foreach(var element in this.RawValue)
            {
                length += this.GetBytesCountElement(element.Key, element.Value);
            }

            return _length = LimitBytesCount(length);
        }

        internal override void SetBytesCount(int length) => _length = length;
    }
}
