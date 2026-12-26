using System;
using System.Collections.Generic;

namespace LiteDB
{
    public partial class BsonValue
    {
        /// <summary>
        /// Largest size <see cref="GetBytesCount"/> returns, with room for the headers callers add. Values shared by
        /// reference count each time, so a document can reach this size without using that much memory.
        /// </summary>
        internal const int MAX_BYTES_COUNT = int.MaxValue - 1024;

        private protected static int LimitBytesCount(long length) => (int)Math.Min(length, MAX_BYTES_COUNT);

        /// <summary>
        /// Returns how many bytes this BsonValue will consume when converted into binary BSON
        /// If recalc = false, use cached length value (from Array/Document only)
        /// Returns <see cref="MAX_BYTES_COUNT"/> for anything larger
        /// </summary>
        internal virtual int GetBytesCount(bool recalc)
        {
            switch (this.Type)
            {
                case BsonType.Null:
                case BsonType.MinValue:
                case BsonType.MaxValue: return 0;

                case BsonType.Int32: return 4;
                case BsonType.Int64: return 8;
                case BsonType.Double: return 8;
                case BsonType.Decimal: return 16;

                case BsonType.String: return StringEncoding.UTF8.GetByteCount(this.AsString);

                case BsonType.Binary: return this.AsBinary.Length;
                case BsonType.ObjectId: return 12;
                case BsonType.Guid: return 16;

                case BsonType.Boolean: return 1;
                case BsonType.DateTime: return 8;
                case BsonType.Vector: return LimitBytesCount(2 + (4L * this.AsVector.Length));

                case BsonType.Document: return this.AsDocument.GetBytesCount(recalc);
                case BsonType.Array: return this.AsArray.GetBytesCount(recalc);
            }

            throw new ArgumentException();
        }

        /// <summary>
        /// Get how many bytes one single element will used in BSON format
        /// </summary>
        protected int GetBytesCountElement(string key, BsonValue value)
        {
            return LimitBytesCount((long)GetElementOverhead(key, value) + value.GetBytesCount(true));
        }

        private static int GetElementOverhead(string key, BsonValue value)
        {
            // check if data type is variant
            var variant = value.Type == BsonType.String || value.Type == BsonType.Binary || value.Type == BsonType.Guid;

            return
                1 + // element type
                StringEncoding.UTF8.GetByteCount(key) + // CString
                1 + // CString \0
                (variant ? 5 : 0); // bytes.Length + 0x??
        }

        /// <summary>Cache the size of a document or array, which <see cref="GetBytesCount"/> returns when not recalculating.</summary>
        internal virtual void SetBytesCount(int length) { }

        /// <summary>Size of a document or array and of every container in it, counted without recursion.</summary>
        internal static int CountDeepContainer(BsonValue container)
        {
            var walk = new ContainerWalk(container);
            var parents = new Stack<long>();
            var length = 5L;

            while (true)
            {
                if (walk.Next(out var key, out var value))
                {
                    length += GetElementOverhead(key ?? string.Empty, value) + (key == null ? BsonArray.CountDigits(walk.ArrayIndex) : 0);

                    if (value.IsArray || value.IsDocument)
                    {
                        walk.Enter(value);
                        parents.Push(length);
                        length = 5;
                    }
                    else
                    {
                        length += value.GetBytesCount(true);
                    }
                }
                else
                {
                    walk.Container.SetBytesCount(LimitBytesCount(length));
                    if (!walk.Leave()) return LimitBytesCount(length);
                    length += parents.Pop();
                }
            }
        }
    }
}
