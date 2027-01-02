using System;

namespace LiteDB
{
    public partial class LiteQueryable<T>
    {
        private Func<BsonValue, K> CreateGeneratedGroupingKeyDeserializer<K>()
        {
            if (_mapper.TryGetGeneratedProjection<K>(out var projection))
            {
                return projection;
            }

            if (GeneratedScalarConverter.CanConvert(typeof(K)))
            {
                return GeneratedScalarConverter.Convert<K>;
            }

            throw new NotSupportedException($"Grouping key type '{typeof(K).FullName}' requires a registered generated execution map.");
        }
    }
}
