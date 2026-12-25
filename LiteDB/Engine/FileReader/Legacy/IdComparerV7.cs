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
            // equal numbers of different types are the same number as double, and adding zero removes the sign of -0
            if (value.IsNumber) return this.Mix(_seed, unchecked((ulong)BitConverter.DoubleToInt64Bits(value.AsDouble + 0.0)));

            switch (value.Type)
            {
                case BsonType.String: return value.AsString.Aggregate(_seed, (hash, x) => this.Mix(hash, x));
                case BsonType.Binary: return value.AsBinary.Aggregate(_seed, (hash, x) => this.Mix(hash, x));
                case BsonType.Guid: return value.AsGuid.ToByteArray().Aggregate(_seed, (hash, x) => this.Mix(hash, x));
                case BsonType.ObjectId: return value.AsObjectId.ToByteArray().Aggregate(_seed, (hash, x) => this.Mix(hash, x));
                case BsonType.DateTime: return this.Mix(_seed, unchecked((ulong)value.AsDateTime.ToUniversalTime().Ticks));
                case BsonType.Array: return value.AsArray.Aggregate(_seed, (hash, x) => this.Mix(hash, this.Hash(x)));

                // the order of the fields does not matter here
                case BsonType.Document: return value.AsDocument.Values.Aggregate(_seed, (hash, x) => unchecked(hash + this.Hash(x)));
                default: return this.Mix(_seed, unchecked((ulong)value.GetHashCode()));
            }
        }

        private ulong Mix(ulong hash, ulong value)
        {
            hash = unchecked((hash ^ value) * _factor);

            return hash ^ (hash >> 29);
        }
    }
}
