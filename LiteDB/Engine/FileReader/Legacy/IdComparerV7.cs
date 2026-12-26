using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Hashes keys and ids with a random seed. A file could have thousands of ids with the same normal hash code, and then each
    /// lookup would compare all of them.
    /// </summary>
    internal sealed class IdComparerV7 : IEqualityComparer<BsonValue>
    {
        public static readonly IdComparerV7 Instance = new IdComparerV7();

        private readonly ulong _seed = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
        private readonly ulong _factor = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0) | 1;

        public bool Equals(BsonValue x, BsonValue y) => x.Equals(y);

        public int GetHashCode(BsonValue value)
        {
            var hash = this.Hash(value);

            return unchecked((int)(hash ^ (hash >> 32)));
        }

        private ulong Hash(BsonValue value)
        {
            if (value.IsNumber) return this.HashNumber(value);

            switch (value.Type)
            {
                case BsonType.String: return value.AsString.Aggregate(_seed, (hash, x) => this.Mix(hash, x));
                case BsonType.Binary: return value.AsBinary.Aggregate(_seed, (hash, x) => this.Mix(hash, x));
                case BsonType.Guid: return value.AsGuid.ToByteArray().Aggregate(_seed, (hash, x) => this.Mix(hash, x));
                case BsonType.ObjectId: return value.AsObjectId.ToByteArray().Aggregate(_seed, (hash, x) => this.Mix(hash, x));
                case BsonType.DateTime: return this.Mix(_seed, unchecked((ulong)value.AsDateTime.ToUniversalTime().Ticks));
                case BsonType.Array: return value.AsArray.Aggregate(_seed, (hash, x) => this.Mix(hash, this.Hash(x)));

                // the order of the fields does not matter here
                case BsonType.Document: return value.AsDocument.Aggregate(_seed, (hash, x) => unchecked(hash + this.Mix(this.HashName(x.Key), this.Hash(x.Value))));
                default: return this.Mix(_seed, unchecked((ulong)value.GetHashCode()));
            }
        }

        /// <summary>
        /// Numbers of different types can be equal. All that a double can represent are hashed as double. Only long and decimal have
        /// others, and those are hashed as decimal: many of them can be the same double.
        /// </summary>
        private ulong HashNumber(BsonValue value)
        {
            // adding zero removes the sign of -0
            var number = value.AsDouble + 0.0;

            // all of them are equal, whatever their bits are
            if (double.IsNaN(number)) return this.Mix(_seed, 0x7FF8000000000000);

            if (value.IsInt32 || value.IsDouble || value.CompareTo(new BsonValue(number)) == 0) return this.Mix(_seed, unchecked((ulong)BitConverter.DoubleToInt64Bits(number)));

            // the division removes the zeros at the end
            return decimal.GetBits(value.AsDecimal / 1.0000000000000000000000000000m).Aggregate(_seed, (hash, x) => this.Mix(hash, unchecked((ulong)x)));
        }

        // names that differ only in case are equal
        private ulong HashName(string name) => name.ToUpperInvariant().Aggregate(_seed, (hash, x) => this.Mix(hash, x));

        private ulong Mix(ulong hash, ulong value)
        {
            hash = unchecked((hash ^ value) * _factor);

            return hash ^ (hash >> 29);
        }
    }
}
